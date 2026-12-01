using System.Text.Json;
using Loupedeck.TrinitePlugin;
using static NexusKeypad.Tests.Commun;

namespace NexusKeypad.Tests;

// State written for the Nexus app when the plugin loads, and the installed version read from its package. Temporary
// folders only.
public sealed class EtatPluginTests
{
    [Fact]
    public void Version_et_etat_pour_l_appli_Nexus()
    {
        var dossier = Directory.CreateTempSubdirectory("nexus-etat").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(dossier, "metadata"));
            File.WriteAllText(Path.Combine(dossier, "metadata", "LoupedeckPackage.yaml"), "name: NexusKeypad\nversion: 1.3.1\n");
            Vrai(EtatPlugin.Version(dossier) == "1.3.1", "état : version lue dans le paquet");
            Vrai(EtatPlugin.Version(Path.Combine(dossier, "absent")) == "", "état : pas de paquet, pas de version");
            var etat = Path.Combine(dossier, "status", "keypad.json");
            EtatPlugin.Ecrire("1.3.1", "installed", etat);
            var lu = JsonElement.Parse(File.ReadAllText(etat));
            Vrai(lu.GetProperty("product").GetString() == "keypad" && lu.GetProperty("version").GetString() == "1.3.1"
                && lu.GetProperty("state").GetString() == "idle" && lu.TryGetProperty("checked_at", out _), "état : au contrat de l'appli Nexus");
        }
        finally
        {
            Directory.Delete(dossier, true);
        }
    }

    // The pad's log said « moteur démarré » with no version: a failure could not be tied to the build that ran it.
    [Fact]
    public void Le_demarrage_ecrit_la_version()
    {
        var version = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(Path.Combine(Depot, "plugin", "src", "TrinitePadPlugin.csproj")),
            "<Version>([^<]+)</Version>").Groups[1].Value;
        var paquet = EtatPlugin.LigneDemarrage("1.3.1");
        Vrai(paquet.StartsWith("moteur démarré : ", StringComparison.Ordinal) && paquet.Contains(" 1.3.1 (assemblage " + version + ")", StringComparison.Ordinal),
            $"démarrage : version du paquet et de l'assemblage ({paquet})");
        var sansPaquet = EtatPlugin.LigneDemarrage("");
        Vrai(sansPaquet.Contains($" {version} (assemblage {version})", StringComparison.Ordinal) && sansPaquet.Contains(".NET ", StringComparison.Ordinal),
            $"démarrage : sans paquet, la version de l'assemblage ({sansPaquet})");
    }
}
