using Loupedeck.TrinitePlugin;

namespace NexusKeypad.Tests;

// The sound keys, on made-up outputs: the PC's real sound is never muted.
public sealed class PosteTests
{
    private sealed class SortieEssai : Releve.IAudioEndpointVolume, Releve.IAudioMeterInformation
    {
        public Boolean Coupe { get; private set; }

        public Int32 GetMute(out Boolean coupe) { coupe = this.Coupe; return 0; }
        public Int32 SetMute(Boolean coupe, ref Guid contexte) { this.Coupe = coupe; return 0; }
        public Int32 GetMasterVolumeLevelScalar(out Single niveau) { niveau = 0.5f; return 0; }
        public Int32 GetPeakValue(out Single crete) { crete = 0; return 0; }

        public Int32 RegisterControlChangeNotify(IntPtr rappel) => throw new NotSupportedException();
        public Int32 UnregisterControlChangeNotify(IntPtr rappel) => throw new NotSupportedException();
        public Int32 GetChannelCount(out UInt32 canaux) => throw new NotSupportedException();
        public Int32 SetMasterVolumeLevel(Single niveau, ref Guid contexte) => throw new NotSupportedException();
        public Int32 SetMasterVolumeLevelScalar(Single niveau, ref Guid contexte) => throw new NotSupportedException();
        public Int32 GetMasterVolumeLevel(out Single niveau) => throw new NotSupportedException();
        public Int32 SetChannelVolumeLevel(UInt32 canal, Single niveau, ref Guid contexte) => throw new NotSupportedException();
        public Int32 SetChannelVolumeLevelScalar(UInt32 canal, Single niveau, ref Guid contexte) => throw new NotSupportedException();
        public Int32 GetChannelVolumeLevel(UInt32 canal, out Single niveau) => throw new NotSupportedException();
        public Int32 GetChannelVolumeLevelScalar(UInt32 canal, out Single niveau) => throw new NotSupportedException();
    }

    [Fact]
    public void Muet_coupe_la_sortie_du_moment_pas_celle_lue_avant()
    {
        // The drawing keeps its output for 2 s: a press right after the default output changed muted the previous one.
        var (a, b) = (new SortieEssai(), new SortieEssai());
        var vraie = Releve.Sortie;
        try
        {
            Releve.Sortie = () => (a, a);
            Assert.False(Releve.Lire().SonCoupe);
            Releve.Sortie = () => (b, b);
            Assert.True(Releve.Basculer(0));
            Assert.False(a.Coupe);
            Assert.True(b.Coupe);
            Assert.True(Releve.Lire().SonCoupe, "the key shows the output just muted");
            Releve.Sortie = () => null;
            Assert.False(Releve.Basculer(0));
        }
        finally
        {
            Releve.Sortie = vraie;
        }
    }

    [Fact]
    public void Page_de_mises_a_jour_jamais_lancee_echoue_aussitot()
    {
        // An empty target is refused before anything is launched; the key kept waiting for the page (20 s for its window,
        // up to 150 s when the app's window was already open).
        var debut = Environment.TickCount64;
        Assert.Equal(Releve.IssueMiseAJour.Echec, Releve.Page("essai", "", ["nexuskeypad-test"], [], [], [], 1, [], [],
            IntPtr.Zero, TestContext.Current.CancellationToken));
        Assert.InRange(Environment.TickCount64 - debut, 0, 5000);
    }
}
