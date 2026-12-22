using Loupedeck.TrinitePlugin;

namespace NexusKeypad.Tests;

// Quand le plugin relance le service Logi pour garder le pad allumé écran éteint (GardeLogi) : le 27/11, deviné
// « allumé » au chargement puis annoncé « éteint » par Windows, il relançait le service toutes les 22 s, la limite d'une
// relance par minute repartant de zéro avec chaque service. Horloge simulée, fichier temporaire ; rien n'est relancé.
public sealed class GardeLogiTests : IDisposable
{
    private readonly String _dossier = Directory.CreateTempSubdirectory("nexuskeypad-garde-").FullName;

    private DateTime _heure = new(2026, 11, 27, 8, 53, 10, DateTimeKind.Utc);

    private String Fichier => Path.Combine(this._dossier, "NexusKeypad", "logi-garde.txt");

    public void Dispose() => Directory.Delete(this._dossier, recursive: true);

    // Un plugin fraîchement chargé (un service relancé) : sa mémoire repart de zéro, le fichier reste.
    private GardeLogi Charger() => new(this.Fichier, () => this._heure);

    [Fact]
    public void Ecran_devine_allume_puis_annonce_eteint_pas_de_relance()
    {
        var garde = this.Charger();
        Assert.False(garde.Relancer(connu: false, eteint: false)); // Windows n'a pas encore répondu : deviné
        Assert.False(garde.Relancer(connu: true, eteint: true)); // éteint depuis avant le chargement
        Assert.False(File.Exists(this.Fichier));
    }

    [Fact]
    public void Ecran_deja_eteint_au_chargement_pas_de_relance()
    {
        var garde = this.Charger();
        Assert.False(garde.Relancer(connu: true, eteint: true));
        Assert.False(garde.Relancer(connu: true, eteint: true));
    }

    [Fact]
    public void Ecran_vu_allume_puis_eteint_une_seule_relance()
    {
        var garde = this.Charger();
        Assert.False(garde.Relancer(connu: true, eteint: false));
        Assert.True(garde.Relancer(connu: true, eteint: true));
        this._heure += TimeSpan.FromSeconds(1);
        Assert.False(garde.Relancer(connu: true, eteint: true)); // toujours éteint : pas de deuxième
        Assert.True(File.Exists(this.Fichier));
    }

    [Fact]
    public void Relance_de_moins_d_une_minute_dans_le_fichier_aucune()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(this.Fichier)!);
        File.WriteAllText(this.Fichier, (this._heure - TimeSpan.FromSeconds(22)).ToString("O"));
        var garde = this.Charger(); // le service relancé il y a 22 s : nouveau plugin, même fichier
        Assert.False(garde.Relancer(connu: true, eteint: false));
        Assert.False(garde.Relancer(connu: true, eteint: true));
    }

    [Fact]
    public void Limite_tenue_d_un_chargement_a_l_autre_puis_relance_apres_une_minute()
    {
        var premier = this.Charger();
        Assert.False(premier.Relancer(connu: true, eteint: false));
        Assert.True(premier.Relancer(connu: true, eteint: true));

        this._heure += TimeSpan.FromSeconds(30);
        var second = this.Charger();
        Assert.False(second.Relancer(connu: true, eteint: false));
        Assert.False(second.Relancer(connu: true, eteint: true));

        this._heure += GardeLogi.Intervalle;
        Assert.False(second.Relancer(connu: true, eteint: false));
        Assert.True(second.Relancer(connu: true, eteint: true));
    }

    // Screen woken then turned off again right after a restart: the restart was dropped for good and the pad stayed dark,
    // whatever Claude asked next. It now waits for its turn, once, and only if the screen is still off.
    [Fact]
    public void Extinction_trop_proche_de_la_precedente_relance_reportee_une_fois()
    {
        var garde = this.Charger();
        garde.Relancer(connu: true, eteint: false);
        Assert.True(garde.Relancer(connu: true, eteint: true));
        this._heure += TimeSpan.FromSeconds(20);
        garde.Relancer(connu: true, eteint: false);
        Assert.False(garde.Relancer(connu: true, eteint: true));
        this._heure += GardeLogi.Intervalle;
        Assert.True(garde.Relancer(connu: true, eteint: true));
        this._heure += GardeLogi.Intervalle;
        Assert.False(garde.Relancer(connu: true, eteint: true));
        Assert.True(GardeLogi.Intervalle > TimeSpan.FromSeconds(65), "Longer than the watch of the previous restart.");
    }

    // The restart of a pad that stayed mute on wake-up holds the same place for a minute: the next screen-off waits for it.
    [Fact]
    public void Extinction_juste_apres_une_relance_de_reveil_relance_reportee()
    {
        var garde = this.Charger();
        garde.Relancer(connu: true, eteint: false);
        garde.Noter();
        this._heure += TimeSpan.FromSeconds(30);
        Assert.False(garde.Relancer(connu: true, eteint: true));
        this._heure += GardeLogi.Intervalle;
        Assert.True(garde.Relancer(connu: true, eteint: true));
    }

    [Fact]
    public void Ligne_du_journal_ne_change_pas_pour_un_point_de_quota()
    {
        Instantane Avec(Double cinq) => Instantane.Vide with { Quotas = [new Quota(cinq, 0.31), null, new Quota(0.1, null)] };
        Assert.Equal(Moteur.ResumeJournal(Avec(0.52)), Moteur.ResumeJournal(Avec(0.53)));
        Assert.Equal(Moteur.ResumeJournal(Avec(0.10)), Moteur.ResumeJournal(Avec(0.49)));
        Assert.NotEqual(Moteur.ResumeJournal(Avec(0.79)), Moteur.ResumeJournal(Avec(0.80)));
        Assert.NotEqual(Moteur.ResumeJournal(Avec(0.98)), Moteur.ResumeJournal(Avec(1.0)));
        Assert.Contains("quota 5 h ≥ 50 % semaine < 50 %", Moteur.ResumeJournal(Avec(0.52)), StringComparison.Ordinal);
    }

    // 13/12: 950 "conversations" lines in 7 days, most for Claude or Antigravity going between idle, working and
    // background, or one more conversation open. Those stay out of the line; opening or closing an app, what calls the
    // user (question, end, permission, error, limit, unseen alert) and a quota band still change it.
    [Fact]
    public void Ligne_du_journal_ne_change_que_pour_un_etat_utile()
    {
        Instantane Avec(Boolean ouverte, params Conversation[] conversations) => Instantane.Vide with
        {
            Conversations = [conversations, [], []], Ouvertes = [conversations.Length, 0, 0], Ouverte = [ouverte, false, false],
        };
        Conversation C(Etat etat, Boolean vu = true, String id = "a") => new(0, id, "t", etat, DateTime.UnixEpoch, DateTime.UnixEpoch, vu);

        var travaille = Moteur.ResumeJournal(Avec(true, C(Etat.Travaille)));
        Assert.Equal(travaille, Moteur.ResumeJournal(Avec(true, C(Etat.Repos))));
        Assert.Equal(travaille, Moteur.ResumeJournal(Avec(true, C(Etat.EnFond))));
        Assert.Equal(travaille, Moteur.ResumeJournal(Avec(true, C(Etat.Travaille), C(Etat.Repos, id: "b"))));
        Assert.Contains("claude : ouvert ;", travaille, StringComparison.Ordinal);

        Assert.NotEqual(travaille, Moteur.ResumeJournal(Avec(false, C(Etat.Travaille))));
        Assert.NotEqual(travaille, Moteur.ResumeJournal(Avec(true)));
        foreach (var etat in new[] { Etat.Attend, Etat.Fini, Etat.Autorisation, Etat.Erreur, Etat.Limite })
        {
            Assert.NotEqual(travaille, Moteur.ResumeJournal(Avec(true, C(etat))));
        }

        Assert.Contains("claude : Fini·alerte ;", Moteur.ResumeJournal(Avec(true, C(Etat.Fini, vu: false))), StringComparison.Ordinal);
        Assert.NotEqual(Moteur.ResumeJournal(Avec(true, C(Etat.Fini))), Moteur.ResumeJournal(Avec(true, C(Etat.Fini, vu: false))));
    }
}
