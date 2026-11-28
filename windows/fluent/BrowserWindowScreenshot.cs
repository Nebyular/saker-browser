using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Windows.Foundation;
using Windows.Foundation.Metadata;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using WinRT;

namespace SakerBrowser;

internal sealed class BrowserWindowImage(byte[] png, int width, int height) : IDisposable
{
    internal byte[] Png { get; } = png;
    internal int Width { get; } = width;
    internal int Height { get; } = height;
    public void Dispose() => Array.Clear(Png);
}

// A user-requested, one-frame WGC session for this MainWindow only. There is no
// display/desktop target, picker or continuous recorder. An ordinary GPU page
// uses only the guarded on-screen browser rectangle, including its layered child.
internal static class BrowserWindowScreenshot
{
    internal const int MaximumPngBytes = 8 * 1024 * 1024;
    internal const int MaximumDimension = 8192;
    internal const long MaximumPixels = 32_000_000;

    internal static Task<BrowserWindowImage> CaptureAsync(MainWindow owner,bool nativePageVisible, CancellationToken cancellation)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(owner);
        if (hwnd == IntPtr.Zero || !IsWindowVisible(hwnd) || IsIconic(hwnd)
            || GetWindowThreadProcessId(hwnd, out var process) == 0 || process != Environment.ProcessId
            || GetAncestor(hwnd, 2) != hwnd)
            throw new InvalidOperationException("Restore this Saker window before capturing it.");

        // WinUI object/handle access stays on its dispatcher. All capture and
        // GPU-copy work runs on the MTA, without blocking a FrameArrived callback.
        if(nativePageVisible)return Task.Run(()=>CaptureVisibleAsync(hwnd,cancellation),cancellation);
        return Task.Run(() => CaptureCoreAsync(hwnd,cancellation), cancellation);
    }

    private static async Task<BrowserWindowImage> CaptureCoreAsync(IntPtr hwnd,CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var token = deadline.Token;
        try {
            token.ThrowIfCancellationRequested();
            if (!GraphicsCaptureSession.IsSupported())
                throw new InvalidOperationException("Window screenshots are unavailable on this device.");
            var item = CreateItem(hwnd);
            ValidateSize(item.Size);
            using var device = CreateDevice();
            using var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(device,
                DirectXPixelFormat.B8G8R8A8UIntNormalized, 1, item.Size);
            using var session = pool.CreateCaptureSession(item);
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
                session.IsCursorCaptureEnabled = false;
            if (ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IncludeSecondaryWindows"))
                session.IncludeSecondaryWindows = false;
            // Keep the system capture border. Do not request borderless access.
            var next = new TaskCompletionSource<Direct3D11CaptureFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            var gate = new object();
            bool accepting = true;
            void Arrived(Direct3D11CaptureFramePool sender, object args)
            {
                lock (gate) {
                    if (!accepting) return;
                    try {
                        var frame = sender.TryGetNextFrame();
                        if (frame == null) return;
                        if (!next.TrySetResult(frame)) frame.Dispose();
                        else accepting = false;
                    } catch (Exception error) { next.TrySetException(error); accepting = false; }
                }
            }
            void Closed(GraphicsCaptureItem sender, object args) => next.TrySetException(
                new InvalidOperationException("The Saker window closed before its screenshot was ready."));
            pool.FrameArrived += Arrived;
            item.Closed += Closed;
            using var registration = token.Register(() => next.TrySetCanceled(token));
            Direct3D11CaptureFrame? captured = null;
            try {
                session.StartCapture();
                captured = await next.Task.ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                ValidateSize(captured.ContentSize);
                // A resize between allocation and capture is retried by the
                // user, rather than encoding clipped or uninitialized pixels.
                if (captured.ContentSize.Width != item.Size.Width || captured.ContentSize.Height != item.Size.Height)
                    throw new InvalidOperationException("The window changed size. Capture it again.");
                using var bitmap = await SoftwareBitmap.CreateCopyFromSurfaceAsync(captured.Surface,
                    BitmapAlphaMode.Ignore).AsTask(token).ConfigureAwait(false);
                var size = captured.ContentSize;
                if (bitmap.PixelWidth < size.Width || bitmap.PixelHeight < size.Height)
                    throw new InvalidOperationException("The full window image was not available. Capture it again.");
                using var png = new CappedPngStream();
                using (var stream = png.AsRandomAccessStream()) {
                    var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream).AsTask(token).ConfigureAwait(false);
                    encoder.SetSoftwareBitmap(bitmap);
                    encoder.BitmapTransform.Bounds = new BitmapBounds { X = 0, Y = 0, Width = (uint)size.Width, Height = (uint)size.Height };
                    encoder.IsThumbnailGenerated = false;
                    await encoder.FlushAsync().AsTask(token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    // Copy before disposing the stream adapter, which owns and
                    // clears its underlying bounded memory stream.
                    return new BrowserWindowImage(png.ToArray(), size.Width, size.Height);
                }
            } finally {
                lock (gate) accepting = false;
                pool.FrameArrived -= Arrived;
                item.Closed -= Closed;
                // Cancellation may win the race just after FrameArrived has
                // delivered ownership. Recover and close that frame as well.
                if (captured == null && next.Task.IsCompletedSuccessfully) captured = next.Task.Result;
                captured?.Dispose();
            }
        } catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) {
            throw new TimeoutException("The window screenshot timed out. You can send feedback without an image.");
        }
    }

    private static async Task<BrowserWindowImage> CaptureVisibleAsync(IntPtr hwnd,CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();using var pixels=BrowserVisibleWindowCapture.Capture(hwnd);using var png=new CappedPngStream();
        using(var stream=png.AsRandomAccessStream()){
            var encoder=await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId,stream).AsTask(cancellation).ConfigureAwait(false);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8,BitmapAlphaMode.Ignore,(uint)pixels.Width,(uint)pixels.Height,96,96,pixels.Pixels);
            encoder.IsThumbnailGenerated=false;await encoder.FlushAsync().AsTask(cancellation).ConfigureAwait(false);cancellation.ThrowIfCancellationRequested();
            return new(png.ToArray(),pixels.Width,pixels.Height);
        }
    }

    private static void ValidateSize(SizeInt32 size)
    {
        if (size.Width <= 0 || size.Height <= 0 || size.Width > MaximumDimension || size.Height > MaximumDimension
            || (long)size.Width * size.Height > MaximumPixels)
            throw new InvalidOperationException("This window is too large for a screenshot. Resize it or send without an image.");
    }

    private static GraphicsCaptureItem CreateItem(IntPtr hwnd)
    {
        var factory = GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>();
        var iid = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");
        var pointer = factory.CreateForWindow(hwnd, ref iid);
        try { return MarshalInspectable<GraphicsCaptureItem>.FromAbi(pointer); }
        finally { if (pointer != IntPtr.Zero) Marshal.Release(pointer); }
    }

    private static IDirect3DDevice CreateDevice()
    {
        IntPtr native = IntPtr.Zero, context = IntPtr.Zero, dxgi = IntPtr.Zero, projected = IntPtr.Zero;
        try {
            var result = D3D11CreateDevice(IntPtr.Zero, 1, IntPtr.Zero, 0x20, IntPtr.Zero, 0, 7, out native, out _, out context);
            if (result < 0) {
                if (context != IntPtr.Zero) { Marshal.Release(context); context = IntPtr.Zero; }
                if (native != IntPtr.Zero) { Marshal.Release(native); native = IntPtr.Zero; }
                result = D3D11CreateDevice(IntPtr.Zero, 5, IntPtr.Zero, 0x20, IntPtr.Zero, 0, 7, out native, out _, out context);
            }
            Marshal.ThrowExceptionForHR(result);
            var iid = new Guid("54EC77FA-1377-44E6-8C32-88FD5F44C84C");
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(native, in iid, out dxgi));
            Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi, out projected));
            return MarshalInterface<IDirect3DDevice>.FromAbi(projected);
        } finally {
            if (projected != IntPtr.Zero) Marshal.Release(projected);
            if (dxgi != IntPtr.Zero) Marshal.Release(dxgi);
            if (context != IntPtr.Zero) Marshal.Release(context);
            if (native != IntPtr.Zero) Marshal.Release(native);
        }
    }

    // WIC can emit an incompressible PNG larger than its source estimate. Cap
    // writes/length during encoding, not only after allocating the whole image.
    private sealed class CappedPngStream : MemoryStream
    {
        private void Check(long end) { if (end > MaximumPngBytes) throw new IOException("The screenshot exceeds 8 MiB. Resize the window or send without an image."); }
        public override void SetLength(long value) { Check(value); base.SetLength(value); }
        public override void Write(byte[] buffer, int offset, int count) { Check(Position + count); base.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer) { Check(Position + buffer.Length); base.Write(buffer); }
        public override void WriteByte(byte value) { Check(Position + 1); base.WriteByte(value); }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        { cancellationToken.ThrowIfCancellationRequested(); Write(buffer, offset, count); return Task.CompletedTask; }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        { cancellationToken.ThrowIfCancellationRequested(); Write(buffer.Span); return ValueTask.CompletedTask; }
        protected override void Dispose(bool disposing)
        {
            if (disposing && TryGetBuffer(out var buffer)) Array.Clear(buffer.Array!);
            base.Dispose(disposing);
        }
    }

    [ComImport, System.Runtime.InteropServices.Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop { IntPtr CreateForWindow(IntPtr hwnd, ref Guid iid); }
    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, uint flags,
        IntPtr featureLevels, uint featureLevelCount, uint sdkVersion, out IntPtr device, out uint featureLevel, out IntPtr context);
    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint process);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", ExactSpelling = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll", ExactSpelling = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsIconic(IntPtr hwnd);
}
