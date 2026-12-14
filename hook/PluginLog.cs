// Journal de l'exécutable du hook : ses échecs, jamais ses réussites (un appel par événement d'IA). EtatsEnDirect et
// Connecteurs (compilés ici pour « --remove » et « connecteur ») y écrivent leurs avertissements et erreurs ; get.ps1
// lit seulement le code de sortie.
namespace Loupedeck.TrinitePlugin
{
    using System;
    using System.Diagnostics.CodeAnalysis;
    using System.IO;
    using System.Text;

    [SuppressMessage("Style", "IDE0060:Remove unused parameter", Justification = "Same signatures as the plugin's PluginLog, called by the shared files; the hook logs failures only.")]
    public static class PluginLog
    {
        public static void Info(String text)
        {
        }

        public static void Warning(String text) => JournalHook.Ecrire("WARN", text);

        public static void Warning(Exception ex, String text) => JournalHook.Ecrire("WARN", text + " : " + JournalHook.Cause(ex));

        public static void Error(Exception ex, String text)
        {
            Console.Error.WriteLine($"{text} : {ex.Message}");
            JournalHook.Ecrire("ERROR", text + " : " + JournalHook.Cause(ex));
        }
    }

    // %USERPROFILE%\.nexus\trinite\logs\hook.log (Connecteurs.FichierJournalHook), hors d'AppData : les hooks de Claude tournent
    // dans son conteneur MSIX, qui redirige en silence leurs écritures sous %LOCALAPPDATA% vers une copie privée que ni le
    // plugin ni les autres IA ne voient. Au-delà de 512 Ko, il passe en hook.1.log (le précédent abandonné) : 1 Mo au plus.
    // Jamais bloquant : une seule tentative, sans attente ; un fichier pris par un autre hook fait perdre la ligne.
    // Jamais de texte de conversation : des libellés fixes, le type de l'exception et le début de son message nettoyé.
    public static class JournalHook
    {
        public const Int64 TailleMax = 512 * 1024;

        // Agent et événement de l'appel en cours (arguments du hook, nettoyés), en tête de chaque ligne.
        public static String Contexte { get; set; } = "-";

        // Seulement dans l'exécutable (Program.Main) : le code compilé dans les tests n'écrit jamais au profil réel.
        public static Boolean Actif { get; set; }

        // Posé par les tests ; null : le fichier du profil (Connecteurs.FichierJournalHook).
        public static String? Chemin { get; set; }

        public static String Fichier => Chemin ?? Connecteurs.FichierJournalHook;

        // Type, code et début du message, coupé au premier guillemet, deux-points, virgule, parenthèse, crochet, barre ou
        // retour à la ligne (ce qui suit peut être un chemin ou un texte venu d'ailleurs), 80 caractères au plus. Compilé
        // sans ses textes (UseSystemResourceKeys), l'exécutable donne pour message « Clé, argument… » : la clé seule reste,
        // jamais l'argument (un caractère de l'entrée JSON, un chemin).
        // Fichier visé, posé par Remplacer : File.Move rend un refus d'accès sans chemin (« NoPathName », 06/12).
        public const String CleChemin = "NexusKeypad.Chemin";

        public static String Cause(Exception ex)
        {
            var message = ex.Message;
            var fin = message.IndexOfAny(['"', '\'', ':', ',', '(', '[', '{', '\\', '/', '\r', '\n']);
            message = (fin < 0 ? message : message[..fin]).Trim();
            message = message.Length > 80 ? message[..80] : message;
            return $"{ex.GetType().Name} 0x{ex.HResult:X8}" + (message.Length > 0 ? " - " + message : "")
                + (ex.Data[CleChemin] is String chemin ? $" ({Lieu(chemin)})" : "");
        }

        // Chemin que le hook a lui-même composé (dossiers fixes, session réduite à lettres, chiffres, « - » et « _ ») :
        // écrit depuis le profil (« ~\.nexus\trinite\claude\s1.json »), sans le nom du compte Windows.
        public static String Lieu(String chemin)
        {
            var profil = Environment.GetEnvironmentVariable("USERPROFILE");
            return !String.IsNullOrEmpty(profil) && chemin.StartsWith(Path.TrimEndingDirectorySeparator(profil) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                ? "~" + chemin[Path.TrimEndingDirectorySeparator(profil).Length..] : chemin;
        }

        // Remplace cible par source (écriture atomique) ; un échec garde le chemin de la cible pour le journal (Cause).
        // Un lecteur qui ouvre la cible sans partage de suppression (antivirus, indexation, un outil qui la lit d'un coup)
        // fait refuser le remplacement par Windows le temps de sa lecture : un état perdu le 06/12 et le 14/12. Ce refus
        // passager est réessayé, borné (10 essais, 300 ms au plus) ; au-delà, l'échec part au journal avec son chemin.
        public const Int32 EssaisRemplacer = 10;

        public static void Remplacer(String source, String cible, Action<Int32>? pause = null)
        {
            for (var essai = 1; ; essai++)
            {
                try
                {
                    File.Move(source, cible, overwrite: true);
                    return;
                }
                catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && essai < EssaisRemplacer && File.Exists(source))
                {
                    (pause ?? System.Threading.Thread.Sleep)(essai * 5);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    ex.Data[CleChemin] = cible;
                    throw;
                }
            }
        }

        // Garde lettres, chiffres, « - » et « _ », 40 caractères au plus.
        public static String Nettoyer(String? texte)
        {
            var propre = new String((texte ?? "").Where(c => Char.IsAsciiLetterOrDigit(c) || c is '-' or '_').Take(40).ToArray());
            return propre.Length > 0 ? propre : "-";
        }

        public static void Ecrire(String niveau, String texte)
        {
            if (!Actif)
            {
                return;
            }

            try
            {
                var chemin = Fichier;
                var ligne = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} | {Environment.ProcessId,6} | {niveau,-5} | {Contexte} | {texte}{Environment.NewLine}";
                Directory.CreateDirectory(Path.GetDirectoryName(chemin)!);
                var fichier = new FileInfo(chemin);
                if (fichier.Exists && fichier.Length >= TailleMax)
                {
                    File.Move(chemin, Path.ChangeExtension(chemin, ".1.log"), overwrite: true);
                }

                using var flux = new FileStream(chemin, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                var octets = Encoding.UTF8.GetBytes(ligne);
                flux.Write(octets, 0, octets.Length);
            }
            catch (Exception)
            {
                // disque plein, dossier refusé, fichier pris : la ligne est perdue, l'IA hôte n'attend jamais
            }
        }
    }
}
