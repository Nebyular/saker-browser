namespace SakerBrowser.SyncTests;

internal static class PassphraseTests
{
    [Test] internal static void GuessableOnesAreRefused()
    {
        foreach(string weak in (string[])["correct horse battery staple","Password123456","P@ssw0rd!2024","qwertyuiopasdfgh","aaaaaaaaaaaaaaaaaaaa","abcdefghijklmnop","to be or not to be, that is the question","liverpool1987liverpool1987","alexalexalexalexalex","Sommerurlaub2024!","iloveyouiloveyou","1234567890123456","obsidian marmalade"])
            Check.That(SyncPassphrase.Bits(weak,"alex")<SyncPassphrase.MinimumBits,$"{weak}: {SyncPassphrase.Bits(weak,"alex"):0}");
        foreach(string good in (string[])["obsidian marmalade trombone gazebo quibble","T7#vq9!Lm2xPz4wK","kestrel-vortex-hammock-lozenge-turnip"])
            Check.That(SyncPassphrase.Bits(good,"alex")>=SyncPassphrase.MinimumBits,$"{good}: {SyncPassphrase.Bits(good,"alex"):0}");
        for(int i=0;i<3000;i++){string made=SyncPassphrase.Suggest();Check.That(made.Length==23&&SyncPassphrase.LongEnough(made)&&SyncPassphrase.Bits(made)>=SyncPassphrase.MinimumBits,$"{made}: {SyncPassphrase.Bits(made):0}");}
        Check.That(!SyncPassphrase.LongEnough("short")&&SyncPassphrase.Bits("")==0,"short");
    }
}
