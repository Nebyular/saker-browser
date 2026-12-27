using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace SakerBrowser;

// Argon2id (RFC 9106, version 1.3) with one lane, and the BLAKE2b (RFC 7693) it is built on. .NET has neither.
// Checked against the sync spec's vectors, the RFCs' and the server's own implementation (tests/SyncTests).
internal static class SyncArgon2
{
    private const int BlockWords=128;

    // Slow and memory-hungry on purpose: call it off the UI thread.
    internal static byte[] Id(ReadOnlySpan<byte> password,ReadOnlySpan<byte> salt,int memoryKiB,int iterations,int length,CancellationToken cancellation=default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(memoryKiB,8);ArgumentOutOfRangeException.ThrowIfLessThan(iterations,1);
        ArgumentOutOfRangeException.ThrowIfLessThan(length,4);ArgumentOutOfRangeException.ThrowIfLessThan(salt.Length,8);
        int lane=memoryKiB/4*4,segment=lane/4;
        // Pinned, so the garbage collector never leaves an unwiped copy behind.
        var memory=GC.AllocateUninitializedArray<ulong>(checked(lane*BlockWords),pinned:true);
        var seed=GC.AllocateArray<byte>(72,pinned:true);var scratch=GC.AllocateArray<ulong>(BlockWords*2,pinned:true);var last=GC.AllocateArray<byte>(1024,pinned:true);
        try{
            First(password,salt,memoryKiB,iterations,length,seed.AsSpan(0,64));
            for(int i=0;i<2;i++){
                BinaryPrimitives.WriteInt32LittleEndian(seed.AsSpan(64),i);
                Long(seed,last);
                for(int w=0;w<BlockWords;w++)memory[i*BlockWords+w]=BinaryPrimitives.ReadUInt64LittleEndian(last.AsSpan(w*8));
            }
            for(int pass=0;pass<iterations;pass++)for(int slice=0;slice<4;slice++){
                cancellation.ThrowIfCancellationRequested();
                Segment(memory,scratch,pass,slice,iterations,lane,segment);
            }
            for(int w=0;w<BlockWords;w++)BinaryPrimitives.WriteUInt64LittleEndian(last.AsSpan(w*8),memory[(lane-1)*BlockWords+w]);
            var tag=new byte[length];Long(last,tag);return tag;
        }finally{
            Array.Clear(memory);Array.Clear(scratch);CryptographicOperations.ZeroMemory(seed);CryptographicOperations.ZeroMemory(last);
        }
    }

    private static void First(ReadOnlySpan<byte> password,ReadOnlySpan<byte> salt,int memoryKiB,int iterations,int length,Span<byte> output)
    {
        var hash=new Blake2b(64);Span<byte> number=stackalloc byte[4];
        void Number(ref Blake2b into,Span<byte> buffer,int value){BinaryPrimitives.WriteInt32LittleEndian(buffer,value);into.Update(buffer);}
        // Lanes, tag length, memory, passes, version, type (2: Argon2id); then each input after its length. No key, no extra data.
        foreach(int value in (ReadOnlySpan<int>)[1,length,memoryKiB,iterations,0x13,2,password.Length])Number(ref hash,number,value);
        hash.Update(password);Number(ref hash,number,salt.Length);hash.Update(salt);Number(ref hash,number,0);Number(ref hash,number,0);
        hash.Finish(output);
    }

    // The variable-length hash H' (RFC 9106, section 3.3).
    private static void Long(ReadOnlySpan<byte> input,Span<byte> output)
    {
        Span<byte> number=stackalloc byte[4],value=stackalloc byte[64];BinaryPrimitives.WriteInt32LittleEndian(number,output.Length);
        var hash=new Blake2b(Math.Min(output.Length,64));hash.Update(number);hash.Update(input);
        if(output.Length<=64){hash.Finish(output);return;}
        hash.Finish(value);
        while(true){
            value[..32].CopyTo(output);output=output[32..];
            int size=Math.Min(output.Length,64);
            hash=new Blake2b(size);hash.Update(value);hash.Finish(value[..size]);
            if(output.Length<=64){value[..size].CopyTo(output);break;}
        }
        CryptographicOperations.ZeroMemory(value);
    }

    private static void Segment(ulong[] memory,ulong[] scratch,int pass,int slice,int passes,int lane,int segment)
    {
        // The first half of the first pass picks blocks without looking at the data (Argon2i), the rest by the data (Argon2d).
        bool independent=pass==0&&slice<2;
        Span<ulong> zero=stackalloc ulong[independent?BlockWords:0],input=stackalloc ulong[independent?BlockWords:0],addresses=stackalloc ulong[independent?BlockWords:0];
        zero.Clear();input.Clear();
        if(independent){input[0]=(ulong)pass;input[2]=(ulong)slice;input[3]=(ulong)lane;input[4]=(ulong)passes;input[5]=2;}
        int start=pass==0&&slice==0?2:0;
        for(int index=start;index<segment;index++){
            int current=slice*segment+index,previous=current==0?lane-1:current-1;
            ulong random;
            if(independent){
                if(index==start||index%BlockWords==0){
                    input[6]++;
                    Compress(zero,input,addresses,scratch,false);Compress(zero,addresses,addresses,scratch,false);
                }
                random=addresses[index%BlockWords];
            }else random=memory[previous*BlockWords];
            uint area=(uint)(pass==0?slice*segment+index-1:lane-segment+index-1);
            ulong x=(uint)random;x=x*x>>32;
            uint offset=area-1-(uint)(area*x>>32);
            uint first=pass==0||slice==3?0:(uint)((slice+1)*segment);
            int reference=(int)((first+offset)%(uint)lane);
            Compress(memory.AsSpan(previous*BlockWords,BlockWords),memory.AsSpan(reference*BlockWords,BlockWords),memory.AsSpan(current*BlockWords,BlockWords),scratch,pass>0);
        }
    }

    private static void Compress(ReadOnlySpan<ulong> x,ReadOnlySpan<ulong> y,Span<ulong> output,ulong[] scratch,bool mix)
    {
        var r=scratch.AsSpan(0,BlockWords);var z=scratch.AsSpan(BlockWords,BlockWords);
        x=x[..BlockWords];y=y[..BlockWords];output=output[..BlockWords];
        for(int i=0;i<x.Length;i++)r[i]=x[i]^y[i];
        r.CopyTo(z);
        for(int i=0;i<8;i++)Round(z.Slice(i*16,16),1,0);
        for(int i=0;i<8;i++)Round(z,8,i*2);
        if(mix)for(int i=0;i<output.Length;i++)output[i]^=r[i]^z[i];
        else for(int i=0;i<output.Length;i++)output[i]=r[i]^z[i];
    }

    // BLAKE2b's round on eight pairs of words, each `step` pairs apart, with its additions made multiplicative.
    private static void Round(Span<ulong> z,int step,int at)
    {
        int s=step*2;
        ref ulong w0=ref z[at],w1=ref z[at+1],w2=ref z[at+s],w3=ref z[at+s+1],w4=ref z[at+2*s],w5=ref z[at+2*s+1],w6=ref z[at+3*s],w7=ref z[at+3*s+1],
            w8=ref z[at+4*s],w9=ref z[at+4*s+1],w10=ref z[at+5*s],w11=ref z[at+5*s+1],w12=ref z[at+6*s],w13=ref z[at+6*s+1],w14=ref z[at+7*s],w15=ref z[at+7*s+1];
        ulong a0=w0,a1=w1,a2=w2,a3=w3,b0=w4,b1=w5,b2=w6,b3=w7,c0=w8,c1=w9,c2=w10,c3=w11,d0=w12,d1=w13,d2=w14,d3=w15;
        Quarter(ref a0,ref b0,ref c0,ref d0);Quarter(ref a1,ref b1,ref c1,ref d1);Quarter(ref a2,ref b2,ref c2,ref d2);Quarter(ref a3,ref b3,ref c3,ref d3);
        Quarter(ref a0,ref b1,ref c2,ref d3);Quarter(ref a1,ref b2,ref c3,ref d0);Quarter(ref a2,ref b3,ref c0,ref d1);Quarter(ref a3,ref b0,ref c1,ref d2);
        w0=a0;w1=a1;w2=a2;w3=a3;w4=b0;w5=b1;w6=b2;w7=b3;w8=c0;w9=c1;w10=c2;w11=c3;w12=d0;w13=d1;w14=d2;w15=d3;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static void Quarter(ref ulong a,ref ulong b,ref ulong c,ref ulong d)
    {
        a+=b+2*(ulong)(uint)a*(uint)b;d=BitOperations.RotateRight(d^a,32);c+=d+2*(ulong)(uint)c*(uint)d;b=BitOperations.RotateRight(b^c,24);
        a+=b+2*(ulong)(uint)a*(uint)b;d=BitOperations.RotateRight(d^a,16);c+=d+2*(ulong)(uint)c*(uint)d;b=BitOperations.RotateRight(b^c,63);
    }

    // BLAKE2b without a key, for messages under 2^64 bytes.
    internal struct Blake2b
    {
        private static readonly ulong[] IV=[0x6a09e667f3bcc908,0xbb67ae8584caa73b,0x3c6ef372fe94f82b,0xa54ff53a5f1d36f1,0x510e527fade682d1,0x9b05688c2b3e6c1f,0x1f83d9abfb41bd6b,0x5be0cd19137e2179];
        private static readonly byte[] Sigma=[
            0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15, 14,10,4,8,9,15,13,6,1,12,0,2,11,7,5,3, 11,8,12,0,5,2,15,13,10,14,3,6,7,1,9,4,
            7,9,3,1,13,12,11,14,2,6,5,10,4,0,15,8, 9,0,5,7,2,4,10,15,14,1,11,12,6,8,3,13, 2,12,6,10,0,11,8,3,4,13,7,5,15,14,1,9,
            12,5,1,15,14,13,4,10,0,7,6,3,9,2,8,11, 13,11,7,14,12,1,3,9,5,0,15,4,8,6,2,10, 6,15,14,9,11,3,0,8,12,2,13,7,1,4,10,5,
            10,2,8,4,7,6,1,5,15,11,9,14,3,12,13,0, 0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15, 14,10,4,8,9,15,13,6,1,12,0,2,11,7,5,3];
        private readonly ulong[] state;private readonly byte[] buffer;private readonly int size;private int used;private ulong count;

        internal Blake2b(int size)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(size,1);ArgumentOutOfRangeException.ThrowIfGreaterThan(size,64);
            this.size=size;state=(ulong[])IV.Clone();state[0]^=0x01010000u^(uint)size;buffer=new byte[128];
        }

        internal void Update(ReadOnlySpan<byte> data)
        {
            while(data.Length>0){
                // A full block is kept until more arrives, since the last one is hashed differently.
                if(used==128){count+=128;Block(false);used=0;}
                int take=Math.Min(128-used,data.Length);data[..take].CopyTo(buffer.AsSpan(used));used+=take;data=data[take..];
            }
        }

        internal void Finish(Span<byte> output)
        {
            count+=(ulong)used;buffer.AsSpan(used).Clear();Block(true);
            Span<byte> whole=stackalloc byte[64];
            for(int i=0;i<8;i++)BinaryPrimitives.WriteUInt64LittleEndian(whole[(i*8)..],state[i]);
            whole[..size].CopyTo(output);
            CryptographicOperations.ZeroMemory(whole);CryptographicOperations.ZeroMemory(buffer);Array.Clear(state);
        }

        private readonly void Block(bool last)
        {
            Span<ulong> m=stackalloc ulong[16],v=stackalloc ulong[16];
            for(int i=0;i<16;i++)m[i]=BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(i*8));
            state.CopyTo(v);IV.CopyTo(v[8..]);v[12]^=count;if(last)v[14]=~v[14];
            for(int round=0;round<12;round++){
                var s=Sigma.AsSpan(round*16,16);
                Mix(v,0,4,8,12,m[s[0]],m[s[1]]);Mix(v,1,5,9,13,m[s[2]],m[s[3]]);Mix(v,2,6,10,14,m[s[4]],m[s[5]]);Mix(v,3,7,11,15,m[s[6]],m[s[7]]);
                Mix(v,0,5,10,15,m[s[8]],m[s[9]]);Mix(v,1,6,11,12,m[s[10]],m[s[11]]);Mix(v,2,7,8,13,m[s[12]],m[s[13]]);Mix(v,3,4,9,14,m[s[14]],m[s[15]]);
            }
            for(int i=0;i<8;i++)state[i]^=v[i]^v[i+8];
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(m));CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(v));
        }

        private static void Mix(Span<ulong> v,int a,int b,int c,int d,ulong x,ulong y)
        {
            v[a]+=v[b]+x;v[d]=BitOperations.RotateRight(v[d]^v[a],32);v[c]+=v[d];v[b]=BitOperations.RotateRight(v[b]^v[c],24);
            v[a]+=v[b]+y;v[d]=BitOperations.RotateRight(v[d]^v[a],16);v[c]+=v[d];v[b]=BitOperations.RotateRight(v[b]^v[c],63);
        }
    }
}
