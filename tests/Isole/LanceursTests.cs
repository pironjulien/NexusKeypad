using System.Runtime.InteropServices;
using System.Text.Json;
using Loupedeck.TrinitePlugin;

namespace NexusKeypad.Tests;

// Launching the official apps, offline: no call to the real start paths, to the PC's processes or to its network.
public sealed class LanceursTests
{
    private static void Vrai(Boolean condition, String regle) => Assert.True(condition, regle);

    [Theory]
    [InlineData(EtatLancement.Relancer)]
    [InlineData(EtatLancement.Absent)]
    [InlineData(EtatLancement.Erreur)]
    public void Aucun_lancement_si_l_application_ne_peut_pas_l_etre(EtatLancement etat)
    {
        var appels = 0;
        var resultat = Lanceurs.ExecuterDemarrage(new(etat, "test"), () => { appels++; return true; }, () => true, _ => { });
        Vrai(!resultat && appels == 0, $"{etat} : aucun lancement");
    }

    [Theory]
    [InlineData("claude", @"C:\Program Files\WindowsApps\AnthropicPBC.Claude_6.28899.6.0_x64__fnn82j28hfe8t\app\Claude.exe", true)]
    [InlineData("claude", @"C:\Users\u\AppData\Local\Claude-Data\anthropicpbc.claude_x\claude-code\2.1.330\9424831ad51c\claude.exe", false)]
    [InlineData("claude", @"C:\Users\u\.local\bin\claude.exe", false)]
    [InlineData("claude", null, false)]
    [InlineData("node", @"C:\Program Files\WindowsApps\AnthropicPBC.Claude_6.28899.6.0_x64__fnn82j28hfe8t\app\Claude.exe", false)]
    public void Le_moteur_Claude_Code_n_est_pas_l_appli_Claude(String nom, String? executable, Boolean attendu)
    {
        // App closed, a Claude Code engine running (terminal, logon maintenance): the launcher answered "app connected"
        // and the head no longer started the app. Same rule as the observer: only the Electron app counts.
        Vrai(Lanceurs.ClaudeAttendu(nom, executable, f => f.EndsWith(@"\app\resources\app.asar", StringComparison.OrdinalIgnoreCase)) == attendu,
            $"{nom} {executable}");
    }

    [Fact]
    public void Demarrage_unique_et_preuve()
    {
        Vrai(Lanceurs.ExecuterDemarrage(new(EtatLancement.Pret, "test"), () => throw new InvalidOperationException("unexpected launch"),
            () => throw new InvalidOperationException("unexpected probe"), _ => { }), "application prête : rien à lancer");
        var lancement = 0;
        var lectures = 0;
        Vrai(Lanceurs.ExecuterDemarrage(new(EtatLancement.Fermee, "test"), () => { lancement++; return true; },
            () => ++lectures == 4, _ => { }) && lancement == 1 && lectures == 4, "démarrage unique puis preuve retardée");
        lancement = 0;
        Vrai(!Lanceurs.ExecuterDemarrage(new(EtatLancement.Fermee, "test"), () => { lancement++; return true; },
            () => false, _ => { }) && lancement == 1, "port muet : échec sans deuxième lancement");
        Vrai(!Lanceurs.ExecuterDemarrage(new(EtatLancement.Fermee, "test"), () => false,
            () => throw new InvalidOperationException("unexpected probe"), _ => { }), "lancement refusé : pas de preuve inventée");
        lancement = 0;
        lectures = 0;
        Vrai(Lanceurs.ExecuterDemarrage(new(EtatLancement.Masquee, "test"), () => { lancement++; return true; },
            () => ++lectures == 3, _ => { }) && lancement == 1 && lectures == 3, "fenêtre masquée : réactivation unique puis page vérifiée");
    }

    [Fact]
    public void Antigravity_reste_en_arriere_plan_apres_sa_fenetre_fermee()
    {
        Vrai(Lanceurs.FinirEnArrierePlan(2, 1, 0), "Antigravity sans fenêtre après sa fermeture : relance menée à bout");
        Vrai(!Lanceurs.FinirEnArrierePlan(2, 1, 1), "fenêtre encore ouverte (confirmation, enregistrement) : jamais terminée");
        Vrai(!Lanceurs.FinirEnArrierePlan(2, 0, 0), "appli déjà sortie : rien à terminer");
        Vrai(!Lanceurs.FinirEnArrierePlan(0, 1, 0), "Claude : jamais terminé");
        Vrai(!Lanceurs.FinirEnArrierePlan(1, 1, 0), "Codex : jamais terminé");
    }

    private static String Page(String url, String socket, String type = "page") => JsonSerializer.Serialize(new[] { new { url, type, webSocketDebuggerUrl = socket } });

    [Fact]
    public void Page_attendue_de_Codex()
    {
        Vrai(Lanceurs.PageAttendue(1, 9223, Page("app://-/index.html", "ws://127.0.0.1:9223/devtools/page/1")), "page principale Codex reconnue");
        Vrai(!Lanceurs.PageAttendue(1, 9223, Page("app://-/index.html?initialRoute=%2Favatar-overlay", "ws://127.0.0.1:9223/devtools/page/1")), "bulle Codex refusée");
        Vrai(!Lanceurs.PageAttendue(1, 9223, Page("https://example.com", "ws://127.0.0.1:9223/devtools/page/1")), "navigateur quelconque refusé");
        Vrai(!Lanceurs.PageAttendue(1, 9223, Page("app://-/index.html", "ws://example.com:9223/devtools/page/1")), "socket distant refusé");
        Vrai(!Lanceurs.PageAttendue(1, 9223, Page("app://-/index.html", "ws://127.0.0.1:9227/devtools/page/1")), "autre port refusé");
        Vrai(!Lanceurs.PageAttendue(1, 9223, Page("app://-/index.html", "ws://127.0.0.1:9223/devtools/page/1", "worker")), "worker refusé");
        Vrai(!Lanceurs.PageAttendue(2, 9227, Page("http://localhost:12345/", "ws://127.0.0.1:9227/devtools/page/1")), "Antigravity n'est plus lu par son port");
    }

    [Fact]
    public void Etat_d_Antigravity_par_son_sidecar_jamais_a_relancer()
    {
        var frais = TimeSpan.FromSeconds(4);
        Vrai(Lanceurs.EtatAntigravity(true, frais).Etat == EtatLancement.Pret, "fenêtre ouverte et sidecar qui publie : relié");
        Vrai(Lanceurs.EtatAntigravity(false, frais).Etat == EtatLancement.Masquee, "fenêtre fermée dans la zone de notification : rouvrir sans relance");
        Vrai(Lanceurs.EtatAntigravity(true, TimeSpan.MaxValue).Etat == EtatLancement.Erreur, "aucune publication : liaison inconnue, appli utilisable");
        Vrai(Lanceurs.EtatAntigravity(true, Lanceurs.FraicheurAgy + TimeSpan.FromSeconds(1)).Etat == EtatLancement.Erreur, "publication ancienne : sidecar arrêté");
        foreach (var fenetre in (Boolean[])[true, false])
        {
            foreach (var age in (TimeSpan[])[frais, TimeSpan.MaxValue])
            {
                Vrai(Lanceurs.EtatAntigravity(fenetre, age).Etat != EtatLancement.Relancer, "Antigravity n'est jamais à relancer pour le pad (plus de port de débogage)");
            }
        }
    }

    [Fact]
    public void Etat_de_la_page_Codex_sans_faux_diagnostic()
    {
        Vrai(Lanceurs.EtatPage(1, 9223, "[ ]", false).Etat == EtatLancement.Masquee, "port connu sans fenêtre ni cible : rouvrir sans relance");
        Vrai(Lanceurs.EtatPage(1, 9223, "[ ]", true).Etat != EtatLancement.Masquee, "fenêtre visible sans cible : jamais prête ni simplement masquée");
        Vrai(Lanceurs.EtatPage(1, 9223, "{}", false).Etat != EtatLancement.Masquee, "réponse non liste : jamais prise pour une fenêtre fermée");
        Vrai(Lanceurs.EtatPage(1, 9223, "broken", false).Etat == EtatLancement.Erreur, "liste illisible : erreur de lecture sans faux diagnostic de relance");
        Vrai(Lanceurs.EtatPage(1, 9223, Page("https://example.com", "ws://127.0.0.1:9223/devtools/page/1"), false).Etat == EtatLancement.Relancer,
            "page d'une autre origine : pas une simple fenêtre masquée");
    }

    [Fact]
    public void Commande_Antigravity_et_arguments_exacts()
    {
        var exe = @"C:\Program Files\Antigravity\Antigravity.exe";
        var commande = Lanceurs.CommandeAntigravity(exe);
        Vrai(commande.FileName == exe && commande.Arguments.Length == 0 && commande.ArgumentList.Count == 0
            && commande.WorkingDirectory == @"C:\Program Files\Antigravity", "lancé tel quel, comme par son raccourci : aucun port de débogage");
        var originaux = new[] { "", "a b", "quote\"value", @"end\", @"spaces\ and\", "é & % $(literal)", "line\nbreak" };
        var natif = ArgumentsWindows.Decoder("fixture.exe " + UserApplication.ArgumentString(originaux));
        Vrai(natif.Skip(1).SequenceEqual(originaux), "Le parseur Windows relit chaque argument exact, sans interprétation shell ni perte des barres finales.");
        Vrai(Lanceurs.IdentiteAntigravity("Antigravity.exe", "Antigravity", "Google"), "identité officielle acceptée");
        Vrai(!Lanceurs.IdentiteAntigravity("other.exe", "Antigravity", "Google")
            && !Lanceurs.IdentiteAntigravity("Antigravity.exe", "Other", "Google")
            && !Lanceurs.IdentiteAntigravity("Antigravity.exe", "Antigravity", "Other"), "homonymes non officiels refusés");
        // Sidecar du relais : l'exécutable d'Antigravity en mode Node, appli fermée (pad sur « Relancer », 11/11).
        Vrai(LigneDeCommande.Auxiliaire("\"C:\\Users\\u\\AppData\\Local\\Programs\\antigravity\\Antigravity.exe\"  --import=file:///C:/Users/u/.gemini/antigravity/lib/node_modules/sidecar_sdk/register_loader.js main.mjs")
            && LigneDeCommande.Auxiliaire("\"Antigravity.exe\" --type=renderer --user-data-dir=x"), "auxiliaires Node et Electron écartés");
        Vrai(!LigneDeCommande.Auxiliaire("\"C:\\Users\\u\\AppData\\Local\\Programs\\antigravity\\Antigravity.exe\" --remote-debugging-port=9227 --remote-debugging-address=127.0.0.1")
            && !LigneDeCommande.Auxiliaire("\"Antigravity.exe\""), "appli principale gardée");
    }

    private static class ArgumentsWindows
    {
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CommandLineToArgvW(String line, out Int32 count);
        [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);

        public static String[] Decoder(String line)
        {
            var memory = CommandLineToArgvW(line, out var count);
            if (memory == IntPtr.Zero) { throw new InvalidOperationException("Arguments Windows illisibles."); }
            try { return Enumerable.Range(0, count).Select(i => Marshal.PtrToStringUni(Marshal.ReadIntPtr(memory, i * IntPtr.Size))).ToArray(); }
            finally { LocalFree(memory); }
        }
    }
}
