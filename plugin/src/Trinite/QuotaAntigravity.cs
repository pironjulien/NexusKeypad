namespace Loupedeck.TrinitePlugin
{
    using System;
    using System.Globalization;
    using System.Linq;
    using System.Text.Json;
    using System.Text.RegularExpressions;

    public enum IssueQuota { Lu, SidecarAbsent, Ancien, Illisible }

    // Quota d'Antigravity : le résumé que sa page Settings › Models affiche (groupes de modèles, fenêtres de 5 h et d'une
    // semaine), publié par le sidecar du connecteur (nexuskeypad-hook sidecar antigravity, hook\SidecarAntigravity.cs)
    // dans ~\.nexus\trinite\api\antigravity-quota.json, au plus toutes les 10 min et à la demande du pad. Le pad ne lit
    // plus l'écran d'Antigravity par son port de débogage ni aucun jeton : le sidecar reçoit d'Antigravity lui-même
    // l'adresse et le jeton qu'il donne à ses sidecars.
    public static class QuotaAntigravity
    {
        // Changé seulement par les tests.
        public static String FichierApi { get; set; } = System.IO.Path.Combine(Environment.GetEnvironmentVariable("USERPROFILE") ?? "",
            ".nexus", "trinite", "api", "antigravity-quota.json");

        public static String Demande => System.IO.Path.ChangeExtension(FichierApi, ".request");

        // Au-delà, la publication n'est plus celle d'un sidecar vivant (il relit toutes les 10 min).
        public static readonly TimeSpan Fraicheur = TimeSpan.FromMinutes(25);

        public static IssueQuota Derniere { get; private set; } = IssueQuota.Lu;

        // Dernière issue écrite au journal : un échec tu (Antigravity fermé) n'y annonce pas non plus son rétablissement.
        internal static IssueQuota Signalee { get; private set; } = IssueQuota.Lu;

        // Le sidecar démarre avec Antigravity et publie son premier relevé dans la foulée : jusque-là, la publication
        // présente est celle d'avant la fermeture.
        public static readonly TimeSpan DelaiSidecar = TimeSpan.FromMinutes(2);

        // Un échec de lecture ne compte qu'avec Antigravity ouvert depuis assez longtemps (null : fermé).
        internal static Boolean EchecSignificatif(DateTime? ouvertDepuis, DateTime maintenant) =>
            ouvertDepuis is { } depuis && maintenant - depuis >= DelaiSidecar;

        private static readonly Object VerrouIssue = new();

        // Dernière publication du sidecar (lu : son heure) ; null si absente, ancienne ou illisible, cause notée.
        // selection : la famille du modèle choisi dans Antigravity, si elle est connue.
        // signaler : faux quand un échec est attendu (Antigravity fermé, ou ouvert depuis moins de DelaiSidecar) ; sa cause
        // reste dans Derniere, sans ligne au journal.
        public static Quota? Lire(out DateTime lu, String? selection = null, Boolean signaler = true)
        {
            lu = DateTime.MinValue;
            String texte;
            try
            {
                using var flux = new System.IO.FileStream(FichierApi, System.IO.FileMode.Open, System.IO.FileAccess.Read,
                    System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete);
                using var lecteur = new System.IO.StreamReader(flux);
                texte = lecteur.ReadToEnd();
            }
            catch (Exception)
            {
                Noter(IssueQuota.SidecarAbsent, signaler);
                return null;
            }

            var quota = AnalyserApi(texte, out lu, selection);
            Noter(quota is null ? IssueQuota.Illisible : DateTime.UtcNow - lu > Fraicheur ? IssueQuota.Ancien : IssueQuota.Lu, signaler);
            return quota is not null && DateTime.UtcNow - lu <= Fraicheur ? quota : null;
        }

        // Relevé avancé (touche d'utilisation, pilote) : le sidecar relit au plus une fois par minute.
        public static void Demander()
        {
            try
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Demande)!);
                System.IO.File.WriteAllText(Demande, "");
                System.IO.File.SetLastWriteTimeUtc(Demande, DateTime.UtcNow);
            }
            catch (Exception e)
            {
                PluginLog.Error(e, "relevé du quota d'Antigravity demandé");
            }
        }

        // {at, groups:[{name, buckets:[{window: "5h"|"weekly", remaining, reset}]}]} → groupes de quota (part utilisée,
        // remise à zéro), famille de chaque groupe par son nom. Null si rien de lisible.
        public static Quota? AnalyserApi(String? json, out DateTime lu, String? selection = null)
        {
            lu = DateTime.MinValue;
            try
            {
                using var doc = JsonDocument.Parse(json ?? "");
                var r = doc.RootElement;
                if (!r.TryGetProperty("at", out var at) || at.ValueKind != JsonValueKind.String || !r.TryGetProperty("groups", out var liste)
                    || liste.ValueKind != JsonValueKind.Array)
                {
                    return null;
                }

                lu = at.GetDateTime().ToUniversalTime();
                var groupes = new System.Collections.Generic.List<GroupeQuota>();
                foreach (var g in liste.EnumerateArray())
                {
                    var nom = g.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                    var famille = FamilleGroupe(nom);
                    if (famille is null || !g.TryGetProperty("buckets", out var fenetres) || fenetres.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    foreach (var b in fenetres.EnumerateArray())
                    {
                        var fenetre = b.TryGetProperty("window", out var w) && w.ValueKind == JsonValueKind.String ? w.GetString() : null;
                        if (fenetre is not ("5h" or "weekly") || !b.TryGetProperty("remaining", out var reste) || reste.ValueKind != JsonValueKind.Number
                            || reste.GetDouble() is < 0 or > 1)
                        {
                            continue;
                        }

                        DateTime? fin = b.TryGetProperty("reset", out var f) && f.ValueKind == JsonValueKind.String && f.TryGetDateTime(out var d)
                            ? d.ToUniversalTime() : null;
                        groupes.Add(new(fenetre == "5h", 1 - reste.GetDouble(), fin, famille == "gemini", famille));
                    }
                }

                return groupes.Count == 0 ? null
                    : Actuel(new(null, null) { Groupes = groupes, GroupeSelectionne = selection }, lu);
            }
            catch (Exception)
            {
                return null;
            }
        }

        // « Gemini Models », « Gemini 4 Argon », « Claude and GPT models » : les groupes de la page Settings › Models.
        internal static String? FamilleGroupe(String? nom) =>
            String.IsNullOrWhiteSpace(nom) ? null
            : Regex.IsMatch(nom, @"\bArgon\b", RegexOptions.IgnoreCase) ? "argon"
            : Regex.IsMatch(nom, @"^\s*Gemini\b", RegexOptions.IgnoreCase) ? "gemini"
            : Regex.IsMatch(nom, @"\b(?:Claude|GPT)\b", RegexOptions.IgnoreCase) ? "claude-gpt" : null;

        public static String Message(IssueQuota issue) => issue switch
        {
            IssueQuota.Lu => "quota lu",
            IssueQuota.SidecarAbsent => "aucune publication du sidecar NexusKeypad d'Antigravity (sidecar arrêté ou désactivé)",
            IssueQuota.Ancien => "publication du sidecar NexusKeypad trop ancienne (Antigravity fermé ou sidecar arrêté)",
            _ => "publication du sidecar NexusKeypad illisible",
        };

        // Ligne de journal d'un changement d'issue seulement ; null : rien de nouveau.
        public static String? Signal(IssueQuota avant, IssueQuota apres) => avant == apres ? null
            : apres == IssueQuota.Lu ? $"Antigravity : lecture du quota rétablie (avant : {Message(avant)})"
            : $"Antigravity : lecture du quota impossible : {Message(apres)}";

        private static void Noter(IssueQuota issue, Boolean signaler)
        {
            String? ligne;
            lock (VerrouIssue)
            {
                Derniere = issue;
                if (!signaler && issue != IssueQuota.Lu)
                {
                    return;
                }

                ligne = Signal(Signalee, issue);
                Signalee = issue;
            }

            if (ligne is null)
            {
                return;
            }

            if (issue == IssueQuota.Lu)
            {
                PluginLog.Info(ligne);
            }
            else
            {
                PluginLog.Warning(ligne);
            }
        }

        // Jauge à l'instant : chaque groupe passé son heure de remise à zéro est à 0 % (sans heure connue : au bout de sa
        // durée, 5 h ou 7 jours, depuis la lecture lu). Sélection connue : sa famille seulement ; sinon le maximum
        // historique de chaque fenêtre. Un quota d'un autre modèle ne remplace jamais une fenêtre choisie inconnue.
        [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(quota))]
        public static Quota? Actuel(Quota? quota, DateTime lu)
        {
            if (quota is null)
            {
                return null;
            }

            if (quota.Groupes.Count == 0)
            {
                return quota;
            }

            var maintenant = DateTime.UtcNow;
            var groupes = quota.GroupeSelectionne is null ? quota.Groupes
                : quota.Groupes.Where(g => (g.Groupe ?? (g.Principal ? "gemini" : null)) == quota.GroupeSelectionne).ToArray();
            Double? Jauge(Boolean cinq) => groupes.Where(g => g.Cinq == cinq)
                .Select(g => maintenant >= (g.Fin ?? lu + (cinq ? TimeSpan.FromHours(5) : TimeSpan.FromDays(7))) ? 0 : g.Utilise)
                .Select(u => (Double?)u).DefaultIfEmpty(null).Max();
            return new Quota(Jauge(true), Jauge(false)) { Groupes = quota.Groupes, GroupeSelectionne = quota.GroupeSelectionne };
        }

        // Dernière lecture gardée sur disque, avec son détail par groupe (lue au plus tous les quarts d'heure : sans elle, la
        // jauge serait grise après chaque rechargement du plugin) ; reprise jusqu'à 7 jours, la durée de sa fenêtre la
        // plus longue, chaque groupe remis à zéro à son heure.
        // Changé seulement par le vérificateur (fichier temporaire : jamais le vrai cache du plugin en service).
        public static String Fichier { get; set; } = System.IO.Path.Combine(Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? "", "NexusKeypad", "quota-antigravity.json");

        private static readonly Object VerrouFichier = new();

        public static void Garder(Quota quota, DateTime? lu = null)
        {
            lock (VerrouFichier)
            {
                try
                {
                    // Une sélection peut arriver pendant un nouveau relevé. Elle choisit les groupes les plus récents,
                    // sans les remplacer par la copie de consommation plus ancienne de son appelant.
                    if (lu is DateTime date && Garde(out var recente) is { } actuelle && recente > date)
                    {
                        quota = Actuel(actuelle with { GroupeSelectionne = quota.GroupeSelectionne }, recente);
                        lu = recente;
                    }
                    System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Fichier))
                        ?? throw new System.IO.IOException("Chemin sans dossier parent."));
                    System.IO.File.WriteAllText(Fichier + ".tmp", JsonSerializer.Serialize(new
                    {
                        cinq = quota.Cinq,
                        semaine = quota.Semaine,
                        groupes = quota.Groupes.Select(g => new { cinq = g.Cinq, utilise = g.Utilise, fin = g.Fin, principal = g.Principal, groupe = g.Groupe }),
                        groupeSelectionne = quota.GroupeSelectionne,
                        lu = (lu ?? DateTime.UtcNow).ToUniversalTime(),
                    }));
                    System.IO.File.Move(Fichier + ".tmp", Fichier, true);
                }
                catch (Exception e)
                {
                    PluginLog.Error(e, "quota d'Antigravity gardé");
                }
            }
        }

        public static DateTime Lu()
        {
            Garde(out var lu);
            return lu;
        }

        public static Quota? Garde(out DateTime lu)
        {
            lu = DateTime.MinValue;
            try
            {
                using var doc = JsonDocument.Parse(System.IO.File.ReadAllText(Fichier));
                var r = doc.RootElement;
                lu = r.GetProperty("lu").GetDateTime().ToUniversalTime();
                if (DateTime.UtcNow - lu >= TimeSpan.FromDays(7))
                {
                    return null;
                }

                Double? Valeur(String nom) => r.GetProperty(nom).ValueKind == JsonValueKind.Number ? r.GetProperty(nom).GetDouble() : null;
                var groupes = r.TryGetProperty("groupes", out var liste) && liste.ValueKind == JsonValueKind.Array
                    ? liste.EnumerateArray().Select(g => new GroupeQuota(g.GetProperty("cinq").GetBoolean(), g.GetProperty("utilise").GetDouble(),
                        g.GetProperty("fin").ValueKind == JsonValueKind.String ? g.GetProperty("fin").GetDateTime().ToUniversalTime() : null,
                        g.TryGetProperty("principal", out var pr) && pr.ValueKind == JsonValueKind.True,
                        g.TryGetProperty("groupe", out var famille) && famille.ValueKind == JsonValueKind.String ? famille.GetString() : null)).ToList()
                    : [];
                if (groupes.Count == 0)
                {
                    // Ancien format, sans détail : une fenêtre par valeur, remise à zéro à son heure gardée (finCinq,
                    // finSemaine), sinon au bout de sa durée.
                    DateTime? Fin(String nom) => r.TryGetProperty(nom, out var f) && f.ValueKind == JsonValueKind.String ? f.GetDateTime().ToUniversalTime() : null;
                    groupes = [.. new[] { (true, Valeur("cinq"), Fin("finCinq")), (false, Valeur("semaine"), Fin("finSemaine")) }
                        .Select(v => v.Item2 is Double part ? new GroupeQuota(v.Item1, part, v.Item3) : null).OfType<GroupeQuota>()];
                }

                return Actuel(new(Valeur("cinq"), Valeur("semaine")) { Groupes = groupes,
                    GroupeSelectionne = r.TryGetProperty("groupeSelectionne", out var selection) && selection.ValueKind == JsonValueKind.String
                        && selection.GetString() is "gemini" or "claude-gpt" or "argon" ? selection.GetString() : null }, lu);
            }
            catch (Exception)
            {
                return null; // rien de gardé encore
            }
        }

        // Nom du modèle (hook « modelName », ex. « gemini-4-neon-high », « claude-opus-5-5 ») → groupe de quota.
        public static String? FamilleModele(String? modele)
        {
            if (String.IsNullOrWhiteSpace(modele)) { return null; }
            if (Regex.IsMatch(modele, @"\bGemini\s*(?:[0-9.]+\s*)?Argon\b", RegexOptions.IgnoreCase)) { return "argon"; }
            if (Regex.IsMatch(modele, @"\bGemini(?:\b|[0-9])", RegexOptions.IgnoreCase)) { return "gemini"; }
            return Regex.IsMatch(modele, @"\b(?:Claude|GPT|OpenAI)\b", RegexOptions.IgnoreCase) ? "claude-gpt" : null;
        }
    }
}
