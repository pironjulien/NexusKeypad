using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Loupedeck.TrinitePlugin;

namespace NexusKeypad.Tests;

// Launching the official apps, offline: no call to the real start paths, to the PC's processes or to its network.
public sealed class LanceursTests
{
    private static void Vrai(Boolean condition, String regle) => Assert.True(condition, regle);

    [Theory]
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
    public void Etat_de_Codex_par_sa_fenetre_jamais_a_relancer()
    {
        // 16/12/2026 : Codex n'est plus lancé avec un port de débogage ; ouvert, il est relié, jamais « à relancer ».
        Vrai(Lanceurs.EtatCodex(true).Etat == EtatLancement.Pret, "fenêtre visible : relié");
        Vrai(Lanceurs.EtatCodex(false).Etat == EtatLancement.Masquee, "zone de notification : rouvrir sans relance");
    }

    [Fact]
    public void Etat_d_Antigravity_par_son_sidecar_jamais_a_relancer()
    {
        var frais = TimeSpan.FromSeconds(4);
        Vrai(Lanceurs.EtatAntigravity(true, frais).Etat == EtatLancement.Pret, "fenêtre ouverte et sidecar qui publie : relié");
        Vrai(Lanceurs.EtatAntigravity(false, frais).Etat == EtatLancement.Masquee, "fenêtre fermée dans la zone de notification : rouvrir sans relance");
        Vrai(Lanceurs.EtatAntigravity(false, TimeSpan.MaxValue).Etat == EtatLancement.Masquee, "fenêtre fermée et sidecar muet : sa tête la rouvre quand même");
        Vrai(Lanceurs.EtatAntigravity(true, TimeSpan.MaxValue).Etat == EtatLancement.Erreur, "aucune publication : liaison inconnue, appli utilisable");
        Vrai(Lanceurs.EtatAntigravity(true, Lanceurs.FraicheurAgy + TimeSpan.FromSeconds(1)).Etat == EtatLancement.Erreur, "publication ancienne : sidecar arrêté");
    }

    [Fact]
    public void Executable_d_Antigravity_cherche_une_seule_fois_tant_qu_il_reste_valide()
    {
        String? connu = null;
        var recherches = 0;
        var installe = "a.exe";
        String? Lire() => Lanceurs.Retenir(ref connu, exe => exe is not null && exe == installe, () => { recherches++; return installe; });
        Vrai(Lire() == "a.exe" && Lire() == "a.exe" && recherches == 1, "trouvé : plus cherché toutes les 5 s");
        installe = "b.exe";
        Vrai(Lire() == "b.exe" && recherches == 2, "déplacé : cherché de nouveau");
        installe = null;
        Vrai(Lire() is null && Lire() is null && recherches == 4, "absent : une installation est vue au relevé suivant");
    }

    [Fact]
    public void La_dictee_ne_compte_que_l_appli_elle_meme()
    {
        // Claude Code in a terminal, or an Antigravity Node helper, with the app closed: counted by its name alone, it passed
        // for an app that does not answer, and every dictation was refused, Win+H included.
        var racine = typeof(LanceursTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "NexusKeypad.Repository").Value!;
        var gestes = File.ReadAllText(Path.Combine(racine, "plugin", "src", "Trinite", "Gestes.cs"));
        Vrai(!gestes.Contains("GetProcessesByName(Observateur.Processus", StringComparison.Ordinal), "une IA ouverte se lit par Lanceurs.Ouverte");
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
