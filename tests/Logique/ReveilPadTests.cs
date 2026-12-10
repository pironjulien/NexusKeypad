using Loupedeck.TrinitePlugin;

namespace NexusKeypad.Tests;

// Écran rallumé, pad resté noir 1 h 30 le 10/12/2026 : le moteur redessinait ses touches sans voir que le pad ne les
// demandait plus. Un réveil sans aucune demande d'image dans les 10 s relance le service, une seule fois.
public sealed class ReveilPadTests
{
    [Fact]
    public void Pad_muet_apres_le_reveil_une_seule_relance()
    {
        var reveil = new ReveilPad();
        reveil.Reveiller(100);
        Assert.False(reveil.Muet(105, derniereDemande: 90)); // encore dans le délai
        Assert.True(reveil.Muet(110, derniereDemande: 90));
        Assert.False(reveil.Muet(120, derniereDemande: 90)); // déjà relancé pour ce réveil
    }

    [Fact]
    public void Pad_qui_redemande_ses_images_pas_de_relance()
    {
        var reveil = new ReveilPad();
        reveil.Reveiller(100);
        Assert.False(reveil.Muet(101, derniereDemande: 100.4));
        Assert.False(reveil.Muet(130, derniereDemande: 100.4));
    }

    [Fact]
    public void Ecran_reeteint_avant_le_delai_pas_de_relance()
    {
        var reveil = new ReveilPad();
        reveil.Reveiller(100);
        reveil.Eteindre();
        Assert.False(reveil.Muet(130, derniereDemande: 90));
    }

    [Fact]
    public void Sans_reveil_jamais_de_relance()
    {
        Assert.False(new ReveilPad().Muet(1000, derniereDemande: -99));
    }
}
