namespace Loupedeck.TrinitePlugin
{
    using System;
    using System.IO;
    using System.Text;
    using System.Text.Json;
    using System.Text.RegularExpressions;

    // Version du plugin chargé, pour l'appli Nexus : ~/.nexus/status/keypad.json {product, version, state, checked_at,
    // message}, écrit à chaque chargement. Les mises à jour passent par get.ps1 (NexusSystem ou l'IA) ou par Logi
    // Options+ (éditions du Marketplace) : le plugin ne se met jamais à jour lui-même.
    public static class EtatPlugin
    {
        public static String FichierEtat => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nexus", "status", "keypad.json");

        // Version du plugin installé, lue dans son paquet (metadata/LoupedeckPackage.yaml).
        public static String Version(String? dossierPlugin)
        {
            if (dossierPlugin is null)
            {
                return ""; // no plugin folder: no installed version to read
            }

            try
            {
                var yaml = File.ReadAllText(Path.Combine(dossierPlugin, "metadata", "LoupedeckPackage.yaml"));
                return Regex.Match(yaml, @"(?m)^version:\s*(\S+)").Groups[1].Value;
            }
            catch (Exception)
            {
                return "";
            }
        }

        // Première ligne de chaque chargement au journal du pad : édition, version du paquet (sinon de l'assemblage),
        // .NET et Windows, pour rattacher un raté à la version qui tournait.
        public static String LigneDemarrage(String versionPaquet)
        {
            var assemblage = typeof(EtatPlugin).Assembly.GetName();
            var version = assemblage.Version?.ToString(3) ?? "?";
            return $"moteur démarré : {assemblage.Name} {(versionPaquet.Length > 0 ? versionPaquet : version)} (assemblage {version}), "
                + $".NET {Environment.Version}, Windows {Environment.OSVersion.Version}";
        }

        public static void Ecrire(String version, String message, String? fichier = null)
        {
            try
            {
                fichier ??= FichierEtat;
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(fichier)) ?? throw new IOException("Chemin sans dossier parent."));
                var json = JsonSerializer.Serialize(new
                {
                    product = "keypad",
                    version,
                    state = "idle",
                    checked_at = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture),
                    message,
                });
                var temporaire = fichier + ".tmp";
                File.WriteAllText(temporaire, json, new UTF8Encoding(false));
                File.Move(temporaire, fichier, overwrite: true);
            }
            catch (Exception ex)
            {
                PluginLog.Warning(ex, "état du plugin non écrit");
            }
        }
    }
}
