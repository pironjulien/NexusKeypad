// Pad gardé allumé, écran du PC éteint (édition NexusKeypad) : Logi endort le pad sur l'ordre GoToSleep que l'agent
// Options+ envoie à l'extinction ; un service de plugins relancé après cet ordre ne le reçoit pas et garde le pad allumé.
// Le plugin lance ce verbe par WMI (hors du service, qu'il arrête) ; ici, en natif : arrêt coopératif par l'outil officiel
// de Logi, puis surveillance pendant une minute. L'agent relance d'habitude le service une seconde après, mais un service
// relancé peut aussi repartir de lui-même ; sans nouveau service plus de 4 s, il est démarré par l'outil, 3 fois au plus.
// Chaque issue va au journal durable du pad (le service arrêté n'écrit plus rien). L'agent clavier/souris n'est jamais
// touché.
namespace NexusKeypad.Hook;

using System.Diagnostics;
using System.Text;

public static class GarderAllume
{
    public const string Service = "LogiPluginService";
    public const string Extension = "LogiPluginServiceExt";

    // Une seule relance à la fois sur le poste : une seconde, lancée pendant la minute de surveillance de la première, voyait
    // le service arrêté par l'autre et le redémarrait, et chacune arrêtait le service que l'autre venait de relancer (27/11).
    public const string Verrou = @"Global\NexusKeypad.LogiGarderAllume";

    // Dépendances remplaçables par les tests : attente, outil officiel (ordre → réussi), processus vivants (nom, id), horloge,
    // nom du verrou.
    public static int Executer(string journal, Action<TimeSpan>? pause = null, Func<string, bool>? outil = null,
        Func<IReadOnlyList<(string Nom, int Id)>>? processus = null, Func<DateTime>? maintenant = null, string verrou = Verrou)
    {
        pause ??= Thread.Sleep;
        outil ??= OutilOfficiel;
        processus ??= Processus;
        maintenant ??= () => DateTime.UtcNow;

        Mutex seul;
        try
        {
            seul = new Mutex(false, verrou);
        }
        catch (Exception e)
        {
            Ecrire(journal, "ERROR", $"pad gardé allumé : verrou indisponible, {e.GetType().Name} : {e.Message}");
            return 1;
        }

        using (seul)
        {
            bool tenu;
            try
            {
                tenu = seul.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                tenu = true; // la relance précédente est morte en le tenant : il revient à celle-ci
            }

            if (!tenu)
            {
                Ecrire(journal, "INFO ", "pad gardé allumé : une relance est déjà en cours, celle-ci s'arrête");
                return 0;
            }

            try
            {
                return Relancer(journal, pause, outil, processus, maintenant);
            }
            finally
            {
                seul.ReleaseMutex();
            }
        }
    }

    private static int Relancer(string journal, Action<TimeSpan> pause, Func<string, bool> outil,
        Func<IReadOnlyList<(string Nom, int Id)>> processus, Func<DateTime> maintenant)
    {
        try
        {
            var avant = maintenant();
            pause(TimeSpan.FromSeconds(3)); // l'ordre GoToSleep de l'agent est passé
            if (maintenant() - avant > TimeSpan.FromSeconds(10))
            {
                // Gelée par la veille du PC, la relance arrêtait le service au réveil, sous les doigts de l'utilisateur (21/12).
                Ecrire(journal, "INFO ", "pad gardé allumé : PC mis en veille pendant l'attente, service laissé");
                return 0;
            }

            var anciens = processus().Select(p => p.Id).ToHashSet();
            // Un arrêt annoncé en échec a pu arrêter le service quand même : la surveillance suit dans tous les cas.
            var arret = outil("stop");
            if (!arret)
            {
                Ecrire(journal, "WARN ", "pad gardé allumé : arrêt du service refusé par l'outil de Logi");
            }

            // Un service arrêté qui finit de sortir ne compte pas ; une extension encore en vie sans son service non plus
            // (on ne démarre pas un service à côté d'elle).
            var demarrages = 0;
            DateTime? sans = null;
            var fin = maintenant() + TimeSpan.FromSeconds(60);
            while (maintenant() < fin)
            {
                var vivants = processus();
                if (vivants.Any(p => p.Nom == Service && !anciens.Contains(p.Id)))
                {
                    sans = null;
                }
                else if (vivants.Count == 0)
                {
                    sans ??= maintenant();
                    if (maintenant() - sans >= TimeSpan.FromSeconds(4))
                    {
                        if (demarrages == 3)
                        {
                            Ecrire(journal, "ERROR", "pad gardé allumé : le service Logi ne repart pas après 3 démarrages");
                            return 1;
                        }

                        demarrages++;
                        if (!outil("start"))
                        {
                            Ecrire(journal, "WARN ", $"pad gardé allumé : démarrage {demarrages} refusé par l'outil de Logi");
                        }

                        sans = null;
                    }
                }

                pause(TimeSpan.FromMilliseconds(500));
            }

            var restants = processus();
            if (!restants.Any(p => p.Nom == Service && !anciens.Contains(p.Id)))
            {
                // L'ancien service encore là : il n'a pas pris l'arrêt, le pad suit Logi (endormi), mais il tourne.
                var ancien = restants.Any(p => p.Nom == Service);
                Ecrire(journal, ancien ? "WARN " : "ERROR", ancien
                    ? "pad gardé allumé : le service Logi n'a pas pris l'arrêt, pad laissé à Logi"
                    : "pad gardé allumé : service Logi absent après 1 min de surveillance");
                return 1;
            }

            Ecrire(journal, "INFO ", demarrages == 0
                ? "pad gardé allumé : service Logi relancé par son agent, vérifié pendant 1 min"
                : $"pad gardé allumé : service Logi démarré par l'outil ({demarrages} fois), vérifié pendant 1 min");
            return 0;
        }
        catch (Exception e)
        {
            Ecrire(journal, "ERROR", $"pad gardé allumé : {e.GetType().Name} : {e.Message}");
            return 1;
        }
    }

    private static List<(string Nom, int Id)> Processus()
    {
        var liste = new List<(string, int)>();
        foreach (var nom in new[] { Service, Extension })
        {
            foreach (var p in Process.GetProcessesByName(nom))
            {
                using (p)
                {
                    liste.Add((nom, p.Id));
                }
            }
        }

        return liste;
    }

    // L'outil officiel de Logi (stop / start), lancé par ce processus déjà détaché du service ; 30 s au plus.
    private static bool OutilOfficiel(string ordre)
    {
        var chemin = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Logi", "LogiPluginService", "LogiPluginServiceTool.exe");
        if (!File.Exists(chemin))
        {
            return false;
        }

        using var p = Process.Start(new ProcessStartInfo(chemin, ordre) { CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(chemin)! });
        return p is not null && p.WaitForExit(30_000) && p.ExitCode == 0;
    }

    // Même format que le journal durable du plugin (JournalDurable), en ajout partagé ; ne lève jamais.
    private static void Ecrire(string journal, string niveau, string texte)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(journal)!);
            using var flux = new FileStream(journal, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            var octets = Encoding.UTF8.GetBytes($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} | {Environment.CurrentManagedThreadId,3} | {niveau} | {texte}{Environment.NewLine}");
            flux.Write(octets, 0, octets.Length);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
