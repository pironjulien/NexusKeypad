namespace Loupedeck.TrinitePlugin
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Runtime.InteropServices;
    using System.Text;
    using System.Text.Json;
    using System.Text.RegularExpressions;

    // Codex : journaux de session, chats du relais, quotas par ses journaux.
    public sealed partial class Observateur
    {
        // Codex : index des noms (session_index.jsonl) + journaux de session ; chats du relais seulement s'ils sont actifs.
        private IEnumerable<Conversation> Codex()
        {
            var index = Path.Combine(DossierCodex, "session_index.jsonl");
            if (File.Exists(index) && File.GetLastWriteTimeUtc(index) != this._indexCodex.Ecrit
                && Lignes(index, 512 * 1024) is { Length: > 0 } lignes)
            {
                var noms = new Dictionary<String, String>();
                foreach (var ligne in lignes)
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(ligne);
                        if (doc.RootElement.GetProperty("id").GetString() is { } id && doc.RootElement.GetProperty("thread_name").GetString() is { } nom)
                        {
                            noms[id] = nom;
                        }
                    }
                    catch (Exception)
                    {
                        // ligne coupée
                    }
                }

                this._indexCodex = (File.GetLastWriteTimeUtc(index), noms);
            }

            var demarrage = this.DemarrageAppli(1);
            foreach (var f in this.JournauxCodex())
            {
                {
                    var id = f.Name.Length > 42 ? f.Name[^42..^6] : null;
                    if (id is null || DateTime.UtcNow - f.LastWriteTimeUtc > Fenetre)
                    {
                        continue;
                    }

                    var entete = Debut(f.FullName, 3000);
                    if (entete.Contains("\"thread_source\":\"subagent\"", StringComparison.Ordinal))
                    {
                        continue; // sous-agent d'un chat : l'appli ne le montre pas à part
                    }

                    if (entete.Contains("\"originator\":\"codex_exec\"", StringComparison.Ordinal))
                    {
                        // `codex exec` lancé par un outil (sonde, script) : absent de la barre latérale de l'appli, son alerte
                        // « Chat Codex » clignotait sans jamais pouvoir s'ouvrir (25/10).
                        continue;
                    }

                    var relais = ChatDuRelais(id, entete, this.ConversationsRelais());
                    var (etat, depuis) = this.EtatCodexGarde(f, relais, id, demarrage);
                    if (relais && etat is not (Etat.Travaille or Etat.EnFond or Etat.Attend or Etat.Autorisation) && DateTime.UtcNow - f.LastWriteTimeUtc > TimeSpan.FromHours(12))
                    {
                        continue; // un réveil du relais ne reste « actif » que 12 h après son dernier message
                    }

                    if (this._nonLusCodexLus && !this.Vu(1, id, depuis) && LuDansCodex(this._codexRegarde, this._nonLusCodex, id, etat, depuis, DateTime.UtcNow))
                    {
                        this.MarquerVu(1, id);
                    }

                    var vu = this.Vu(1, id, depuis);
                    var (sujet, source) = relais ? this.SujetEtSource(f) : (this._indexCodex.Noms.GetValueOrDefault(id) ?? "Chat Codex", -1);
                    var titre = relais ? "Relais · " + sujet : sujet;
                    var regardee = (etat == Etat.Fini && (vu || relais)) || (etat == Etat.Attend && vu); // question vue : « ? » effacé
                    yield return new(1, id, titre, regardee ? Etat.Repos : etat, depuis, f.LastWriteTimeUtc, vu, relais, source);
                }
            }
        }

        // Réveil du relais : un chat que le relais a lui-même ouvert, d'après ses registres (sujet → conversation Codex,
        // chats qu'il possède), ou un chat ouvert dans son propre dossier de projet. Le dossier choisi dans ses réglages
        // (codex_workspace) ne suffit pas : sur le poste de Julien c'est Documents, celui de tous ses chats, et ses chats
        // faisaient courir les messagers sans aucun relais (02/11).
        public static Boolean ChatDuRelais(String id, String entete, IReadOnlySet<String> conversationsRelais) =>
            (id is not null && conversationsRelais.Contains(id))
            || (Champ(entete, "cwd") is { } cwd && String.Equals(Chemin(cwd), Chemin(Path.Combine(Maison, ".nexus", "relay", "codex-projet")), StringComparison.OrdinalIgnoreCase));

        // Conversations Codex ouvertes par le relais : topics\<sujet>\codex.json (« conversation ») et
        // state\codex-owned.json (« threads »), dans ~\.nexus\relay\v1. Relu toutes les 5 s : quelques petits fichiers.
        private IReadOnlySet<String> ConversationsRelais()
        {
            if (DateTime.UtcNow - this._relaisLu.Quand < TimeSpan.FromSeconds(5))
            {
                return this._relaisLu.Ids;
            }

            var ids = new HashSet<String>(StringComparer.OrdinalIgnoreCase);
            var racine = Path.Combine(Maison, ".nexus", "relay", "v1");
            try
            {
                var sujets = Path.Combine(racine, "topics");
                foreach (var fichier in Directory.Exists(sujets) ? Directory.EnumerateFiles(sujets, "codex.json", SearchOption.AllDirectories) : [])
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(Connecteurs.LireTexte(fichier));
                        if (doc.RootElement.TryGetProperty("conversation", out var c) && c.GetString() is { Length: > 0 } conversation)
                        {
                            ids.Add(conversation);
                        }
                    }
                    catch (Exception)
                    {
                        // fichier en cours d'écriture : relu au tour suivant
                    }
                }

                var possedes = Path.Combine(racine, "state", "codex-owned.json");
                if (File.Exists(possedes))
                {
                    using var doc = JsonDocument.Parse(Connecteurs.LireTexte(possedes));
                    if (doc.RootElement.TryGetProperty("threads", out var fils) && fils.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var fil in fils.EnumerateObject())
                        {
                            ids.Add(fil.Name);
                        }
                    }
                }
            }
            catch (Exception)
            {
                return this._relaisLu.Ids; // relecture ratée : la liste précédente
            }

            this._relaisLu = (DateTime.UtcNow, ids);
            return ids;
        }

        private (DateTime Quand, IReadOnlySet<String> Ids) _relaisLu = (DateTime.MinValue, new HashSet<String>());

        private static String Chemin(String dossier)
        {
            try
            {
                return Path.GetFullPath(dossier).TrimEnd('\\', '/');
            }
            catch (Exception)
            {
                return dossier;
            }
        }

        // Journaux de Codex écrits dans la fenêtre. Un chat repris reste dans le dossier de son jour de création : tous les
        // dossiers sont parcourus (quelques dizaines de fichiers), toutes les 10 s ; le dossier du jour, à chaque tour.
        private List<FileInfo> JournauxCodex()
        {
            var sessions = Path.Combine(DossierCodex, "sessions");
            if (!Directory.Exists(sessions))
            {
                return [];
            }

            if (DateTime.UtcNow - this._journauxCodex.Quand > TimeSpan.FromSeconds(10))
            {
                this._journauxCodex = (DateTime.UtcNow, new DirectoryInfo(sessions).EnumerateFiles("rollout-*.jsonl", SearchOption.AllDirectories)
                    .Where(f => DateTime.UtcNow - f.LastWriteTimeUtc <= Fenetre).Select(f => f.FullName).ToList());
            }

            var jour = Path.Combine(sessions, DateTime.Now.ToString("yyyy", CultureInfo.InvariantCulture), DateTime.Now.ToString("MM", CultureInfo.InvariantCulture), DateTime.Now.ToString("dd", CultureInfo.InvariantCulture));
            var noms = Directory.Exists(jour) ? this._journauxCodex.Chemins.Union(Directory.EnumerateFiles(jour, "rollout-*.jsonl")) : this._journauxCodex.Chemins;
            return noms.Select(n => new FileInfo(n)).Where(f => f.Exists).ToList();
        }

        private (DateTime Quand, List<String> Chemins) _journauxCodex = (DateTime.MinValue, []);

        // Sujet et source d'un réveil du relais : son texte cite read(id="…") ; le message <id>.<de>.<vers>.<sujet>.json le nomme.
        private (String Sujet, Int32 Source) SujetEtSource(FileInfo f)
        {
            this._sujets.TryGetValue(f.FullName, out var connuSujet);
            this._sources.TryGetValue(f.FullName, out var connuSource);
            if (connuSujet is not null)
            {
                return (connuSujet, connuSource);
            }

            var m = Regex.Match(Debut(f.FullName, 1 << 20), @"read\(id=\\?""([0-9A-Za-z-]+)");
            var messages = Path.Combine(Maison, ".nexus", "relay", "v1", "messages");
            var fichier = m.Success && Directory.Exists(messages) ? Directory.EnumerateFiles(messages, m.Groups[1].Value + ".*.json").FirstOrDefault() : null;
            var morceaux = fichier is null ? [] : Path.GetFileNameWithoutExtension(fichier).Split('.');
            var sujet = morceaux.Length >= 4 ? String.Join('.', morceaux[3..]) : "NexusRelay";
            var source = fichier is not null ? SourceDuNomDeFichier(Path.GetFileNameWithoutExtension(fichier)) : -1;
            if (source < 0)
            {
                source = SourcePourSujet(sujet, 0);
            }

            if (m.Success)
            {
                this._sujets[f.FullName] = sujet; // le sujet d'un chat ne change plus
                this._sources[f.FullName] = source;
            }

            return (sujet, source);
        }

        // Quota de Codex : le dernier « token_count » de ses journaux de session (Codex LB, l'agrégateur de comptes, est
        // arrêté depuis le 27/11/2026).
        private Quota? QuotaCodex() => QuotaCodexJournaux();

        // Les journaux les plus récents, chats archivés compris (l'archivage les sort
        // de sessions\) et sans limite d'âge (une semaine entamée vaut encore ; une fenêtre passée se lit à 0 %).
        private static readonly String[] DossiersJournauxCodex = ["sessions", "archived_sessions"];

        private static readonly String[] FenetresCodex = ["primary", "secondary"];

        private static Quota? QuotaCodexJournaux()
        {
            var fichiers = DossiersJournauxCodex.Select(d => Path.Combine(DossierCodex, d)).Where(Directory.Exists)
                .SelectMany(d => new DirectoryInfo(d).EnumerateFiles("rollout-*.jsonl", SearchOption.AllDirectories))
                .OrderByDescending(f => f.LastWriteTimeUtc).Take(6).Select(f => f.FullName);
            (DateTime Quand, JsonElement Limites)? meilleur = null;
            foreach (var f in fichiers)
            {
                var ligne = Lignes(f, 256 * 1024).Reverse().FirstOrDefault(l => l.Contains("\"token_count\"", StringComparison.Ordinal)
                    && l.Contains("\"rate_limits\":{", StringComparison.Ordinal)); // rate_limits peut valoir null
                if (ligne is null || Horodatage(ligne) is not DateTime quand || (meilleur is { } m && m.Quand >= quand))
                {
                    continue;
                }

                try
                {
                    using var doc = JsonDocument.Parse(ligne);
                    meilleur = (quand, doc.RootElement.GetProperty("payload").GetProperty("rate_limits").Clone());
                }
                catch (Exception)
                {
                    // ligne d'un autre format
                }
            }

            return meilleur is { } lu ? QuotaCodexLimites(lu.Limites) : null;
        }

        // rate_limits d'un « token_count » → jauges 5 h et longue.
        internal static Quota QuotaCodexLimites(JsonElement limites)
        {
            // Chaque fenêtre reconnue à sa durée (window_minutes) : « primary » n'est pas toujours celle de 5 h (vue seule, d'une
            // semaine, 25/10). Sans part lue : inconnue, jamais 0 %.
            static Double? Fenetre(JsonElement limites, String nom, Int32 minutes, Boolean seule)
            {
                if (!limites.TryGetProperty(nom, out var f) || f.ValueKind != JsonValueKind.Object)
                {
                    return null;
                }

                var duree = f.TryGetProperty("window_minutes", out var w) && w.ValueKind == JsonValueKind.Number ? w.GetInt32() : (Int32?)null;
                if (duree is { } d ? d != minutes : !seule)
                {
                    return null;
                }

                var remise = f.TryGetProperty("resets_at", out var r) && r.ValueKind == JsonValueKind.Number ? DateTimeOffset.FromUnixTimeSeconds(r.GetInt64()).UtcDateTime : (DateTime?)null;
                var part = f.TryGetProperty("used_percent", out var u) && u.ValueKind == JsonValueKind.Number ? u.GetDouble() / 100 : (Double?)null;
                return part is null ? null : remise < DateTime.UtcNow ? 0 : part; // fenêtre passée depuis : remise à zéro
            }

            Double? Duree(Int32 minutes, String parDefaut) =>
                Fenetre(limites, "primary", minutes, parDefaut == "primary") ?? Fenetre(limites, "secondary", minutes, parDefaut == "secondary");

            // Jauge longue : la semaine, sinon la plus longue fenêtre de plus de 5 h que Codex rapporte (forfait sans
            // fenêtre de 5 h ni de semaine : une seule fenêtre de 30 jours, window_minutes 43200, vu le 14/12/2026).
            Double? Longue()
            {
                if (Duree(10080, "secondary") is Double semaine) { return semaine; }
                var autres = FenetresCodex
                    .Select(n => limites.TryGetProperty(n, out var f) && f.ValueKind == JsonValueKind.Object
                        && f.TryGetProperty("window_minutes", out var w) && w.ValueKind == JsonValueKind.Number && w.GetInt32() > 300
                        ? (Nom: n, Minutes: w.GetInt32()) : (Nom: (String?)null, Minutes: 0))
                    .Where(x => x.Nom is not null).OrderByDescending(x => x.Minutes).ToArray();
                return autres.Length > 0 ? Fenetre(limites, autres[0].Nom!, autres[0].Minutes, false) : null;
            }

            return new(Duree(300, "primary"), Longue());
        }

        // État d'un chat Codex, suivi pas à pas dans son journal : seules les lignes ajoutées depuis la lecture précédente sont
        // lues (un tour dépasse souvent 256 Ko : 57 sur 92 le 24/10, jusqu'à 20 Mo ; lire seulement la fin le donnait au
        // repos en plein travail). Le temps fait aussi passer au repos : travail sans écriture depuis 2 h (Codex fermé en
        // plein tour), fin ou question de plus de 12 h. demarrage : lancement de l'appli actuelle ; un travail sans aucun signe
        // depuis lui est mort avec l'appli d'avant. Pas pour un chat du relais, qui tourne dans le serveur du relais.
        internal (Etat, DateTime) EtatCodexGarde(FileInfo f, Boolean relais, String session, DateTime? demarrage = null)
        {
            this._etatsCodex.TryGetValue(f.FullName, out var suivi);
            if (suivi is null || f.Length < suivi.Position)
            {
                suivi = new SuiviCodex(); // nouveau, ou journal réécrit : relu depuis le début
                this._etatsCodex[f.FullName] = suivi;
            }

            // Windows met la date d'écriture à jour en retard (vu 27 min) : la croissance du fichier fait foi (sa taille, pas
            // la position lue, qui s'arrête avant une ligne inachevée).
            if (f.Length != suivi.Taille)
            {
                suivi.Grandi = suivi.Taille == 0 ? f.LastWriteTimeUtc : DateTime.UtcNow;
                suivi.Taille = f.Length;
            }

            if (f.Length > suivi.Position)
            {
                try
                {
                    // Par morceaux de 1 Mo : un journal fait jusqu'à 80 Mo (premier passage après un redémarrage).
                    using var flux = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    flux.Position = suivi.Position;
                    var octets = new Byte[1 << 20];
                    var garde = 0; // début d'une ligne coupée par la fin du morceau précédent
                    Int32 lus;
                    while ((lus = flux.Read(octets, garde, octets.Length - garde)) > 0)
                    {
                        var plein = garde + lus;
                        var fin = Array.LastIndexOf(octets, (Byte)'\n', plein - 1); // ligne en cours d'écriture : relue ensuite
                        if (fin < 0)
                        {
                            if (plein == octets.Length)
                            {
                                Array.Resize(ref octets, octets.Length * 2); // ligne de plus de 1 Mo
                            }

                            garde = plein;
                            continue;
                        }

                        foreach (var ligne in Encoding.UTF8.GetString(octets, 0, fin).Split('\n'))
                        {
                            suivi.Lire(ligne, f.LastWriteTimeUtc);
                        }

                        suivi.Position += fin + 1;
                        garde = plein - (fin + 1);
                        Array.Copy(octets, fin + 1, octets, 0, garde);
                    }
                }
                catch (IOException)
                {
                    // journal pris : relu au tour suivant
                }
            }

            var hook = LireHookCodex(session);
            var (etat, depuis) = suivi.Effectif(relais, DateTime.UtcNow, hook);
            var silence = DateTime.UtcNow - suivi.Grandi;
            var age = DateTime.UtcNow - depuis;
            // La date d'écriture peut être en retard : une ligne ou un hook plus récents comptent aussi.
            var signe = new[] { suivi.Grandi, suivi.DernierEvenement, depuis }.Max();
            return etat switch
            {
                Etat.Travaille or Etat.EnFond when !relais && demarrage > signe => (Etat.Repos, depuis),
                Etat.Travaille or Etat.EnFond when silence > TimeSpan.FromHours(2) => (Etat.Repos, depuis),
                Etat.Fini when age > TimeSpan.FromHours(12) => (Etat.Repos, depuis),
                Etat.Attend or Etat.Autorisation when age > Fenetre => (Etat.Repos, depuis),
                _ => (etat, depuis),
            };
        }

        private readonly Dictionary<String, SuiviCodex> _etatsCodex = [];

        // Le paquet de hooks garde une preuve d'origine : les événements des enfants ont le même session_id que
        // leur parent. Un ancien fichier générique ou une origine ambiguë ne prend donc jamais le pas sur le journal.
        private static JsonElement? LireHookCodex(String session)
        {
            try
            {
                var fichier = Path.Combine(DossierEtats, "codex", session + ".json");
                using var flux = new FileStream(fichier, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var doc = JsonDocument.Parse(flux);
                return doc.RootElement.Clone();
            }
            catch (Exception)
            {
                return null; // absent, non approuvé, illisible ou en cours de remplacement : journaux seuls
            }
        }

        // État d'un journal Codex lu d'un bloc, sans l'usure du temps (vérificateur).
        public static (Etat, DateTime) EtatJournalCodex(IEnumerable<String> lignes, Boolean relais, DateTime maintenant)
        {
            var suivi = new SuiviCodex();
            foreach (var ligne in lignes)
            {
                suivi.Lire(ligne, DateTime.MinValue);
            }

            return suivi.Effectif(relais, maintenant);
        }

        // Même lecteur et même fusion que le pad, sans lire ni écrire le profil Windows (vérificateur).
        public static (Etat, DateTime) EtatJournalCodexAvecHook(IEnumerable<String> lignes, Boolean relais, DateTime maintenant, String hook)
        {
            var suivi = new SuiviCodex();
            foreach (var ligne in lignes) { suivi.Lire(ligne, DateTime.MinValue); }
            try
            {
                using var doc = JsonDocument.Parse(hook);
                return suivi.Effectif(relais, maintenant, doc.RootElement);
            }
            catch (Exception)
            {
                return suivi.Effectif(relais, maintenant);
            }
        }

        private sealed partial class SuiviCodex
        {
            public Int64 Position;
            public Int64 Taille;
            public DateTime Grandi;
            public Etat Etat = Etat.Repos;
            public DateTime Depuis = DateTime.MinValue;
            private Boolean _accord; // Attend un accord pendant le tour (pas une question de fin)
            private readonly HashSet<String> _demandes = []; // appels (call_id) dont cet accord attend la réponse
            private DateTime _debutTour = DateTime.MinValue;
            private String? _tour;
            public DateTime DernierEvenement { get; private set; } = DateTime.MinValue;
            private DateTime _derniereEtape = DateTime.MinValue; // le modèle a continué : début de tour, réflexion, message, appel
            private Boolean _tourTermine;

            // Questions posées par request_user_input_async (call_id → heure) : Codex continue son tour sans attendre, la
            // réponse arrive plus tard, souvent après la fin du tour, dans un message de l'utilisateur
            // <send_user_message_question_reply> dont chaque questionItemId nomme un call_id répondu. Un message ordinaire
            // n'en ferme aucune : l'appli garde la carte tant qu'elle n'a pas sa réponse (relecture de Codex, 27/10).
            // Clé : call_id et rang de la question dans l'appel (un appel peut en poser plusieurs, l'appli permet d'en
            // répondre une seule à la fois).
            private readonly Dictionary<(String Appel, Int32 Rang), DateTime> _questions = [];

            // Une question async ne bloque pas le travail. Après la fin du tour, ses questions restent visibles,
            // pas celles d'un tour précédent.
            // Les anciennes cartes restent dans Codex et peuvent recevoir une réponse tardive ; elles ne bloquent plus
            // l'état d'une nouvelle demande. Un tour interrompu reste au repos, sans fermer ses cartes.
            // Chats du relais : jamais de question à l'utilisateur.
            public (Etat, DateTime) Effectif(Boolean relais, DateTime maintenant, JsonElement? hook = null)
            {
                var (etat, depuis) = this.FusionnerHook(hook, maintenant);
                var ouvertes = this._questions.Values.Where(q => q >= this._debutTour && maintenant - q <= Fenetre).ToList();
                return !relais && ouvertes.Count > 0 && etat is not (Etat.Autorisation or Etat.Travaille or Etat.Repos)
                    ? (Etat.Attend, ouvertes.Max())
                    : (etat, depuis);
            }

            private (Etat, DateTime) FusionnerHook(JsonElement? hook, DateTime maintenant)
            {
                var journal = (this.Etat, this.Depuis);
                try
                {
                    // Les fichiers de journal conservent les questions terminales et l'annulation ; un hook en retard
                    // ne ressuscite ni ce tour ni un ancien tour. Sans identité du tour, le journal reste le secours.
                    if (this._tourTermine || String.IsNullOrEmpty(this._tour) || hook is not { ValueKind: JsonValueKind.Object } h
                        || h.GetProperty("schema").GetInt32() != 1 || h.GetProperty("scope").GetString() != "main"
                        || h.GetProperty("turn_id").GetString() != this._tour)
                    {
                        return journal;
                    }

                    // Fin de l'outil demandé, attestée par le hook : elle règle la demande quoi que le journal ait écrit depuis
                    // (jetons, sortie d'un autre outil). Par son identifiant : la fin d'un autre outil n'en dit rien.
                    if (this._accord && this._demandes.Count > 0 && h.TryGetProperty("finished_tools", out var finis)
                        && this._demandes.IsSubsetOf(finis.EnumerateArray().Select(f => f.GetString() ?? "")))
                    {
                        journal = (Etat.Travaille, this.Depuis);
                    }

                    var quand = DateTimeOffset.FromUnixTimeMilliseconds((Int64)(h.GetProperty("at").GetDouble() * 1000)).UtcDateTime;
                    var noteEtat = h.GetProperty("state").GetString();
                    // Une demande attend tant que le modèle n'a pas continué : un compte de jetons ou la fin d'un autre outil
                    // écrits après elle ne l'éteignent pas (29/12/2026).
                    var enAttente = noteEtat is "perm" or "wait";
                    if (enAttente) { quand = Demande(h, noteEtat!, quand); }
                    if (quand < (enAttente ? this._derniereEtape : this.DernierEvenement) || quand > maintenant) { return journal; }
                    var evenement = h.GetProperty("event").GetString();
                    if (evenement is not ("UserPromptSubmit" or "PreToolUse" or "PostToolUse" or "PermissionRequest"
                        or "SubagentStart" or "SubagentStop" or "Stop" or "Interrupt" or "SessionStart" or "SessionEnd"))
                    {
                        return journal;
                    }

                    var age = maintenant - quand;
                    Etat? etat = noteEtat switch
                    {
                        "run" when age < TimeSpan.FromHours(2) => Etat.Travaille,
                        "perm" when age < Fenetre => Etat.Autorisation,
                        "wait" when age < Fenetre => Etat.Attend,
                        "done" when age < TimeSpan.FromHours(12) => Etat.Fini,
                        "repos" or "end" => Etat.Repos,
                        _ => null,
                    };
                    return etat is { } connu ? (connu, quand) : journal;
                }
                catch (Exception)
                {
                    return journal; // schéma ancien, champ manquant ou type imprévu : aucune supposition
                }
            }

            // Heure de la demande elle-même : les hooks des autres outils redatent le fichier, et un accord refusé y reste noté
            // jusqu'à la fin du tour. unmatched_at : demande que le hook n'a pu rattacher à aucun outil.
            private static DateTime Demande(JsonElement hook, String etat, DateTime quand)
            {
                var heures = hook.TryGetProperty("tools", out var outils)
                    ? outils.EnumerateObject().Where(o => o.Value.GetProperty("state").GetString() == etat)
                        .Select(o => o.Value.GetProperty("at").GetDouble()).ToList()
                    : [];
                if (etat == "perm" && hook.TryGetProperty("unmatched_at", out var seule)) { heures.Add(seule.GetDouble()); }
                return heures.Count > 0 ? DateTimeOffset.FromUnixTimeMilliseconds((Int64)(heures.Max() * 1000)).UtcDateTime : quand;
            }

            // Réponses du modèle dans le journal (response_item) ; les sorties d'outils n'en sont pas.
            private static readonly String[] Etapes = ["\"type\":\"reasoning\"", "\"role\":\"assistant\"",
                "\"type\":\"function_call\"", "\"type\":\"custom_tool_call\"", "\"type\":\"local_shell_call\""];

            // Les mêmes en event_msg. Un début d'outil n'en est pas un : ce peut être celui d'un autre, lancé en parallèle.
            private static readonly String[] Reprise = ["\"type\":\"agent_message\"", "\"type\":\"agent_reasoning\""];

            // Le modèle a continué : la demande en cours a eu sa réponse, accord ou refus.
            private void Continuer(DateTime quand)
            {
                if (quand > this._derniereEtape) { this._derniereEtape = quand; }
                if (this._accord && this.Etat is Etat.Attend or Etat.Autorisation && quand >= this.Depuis)
                {
                    (this.Etat, this._accord) = (Etat.Travaille, false);
                }
            }

            private void Demander(Etat etat, String ligne, DateTime quand)
            {
                if (!this._accord) { this._demandes.Clear(); }
                this._demandes.Add(Champ(ligne, "call_id") ?? ""); // sans identifiant : aucune fin d'outil ne la règle
                (this.Etat, this.Depuis, this._accord) = (etat, quand, true);
            }

            // La même fin d'outil, écrite au journal.
            private void Finir(String ligne)
            {
                if (this._accord && this._demandes.RemoveWhere(d => d.Length > 0 && ligne.Contains($"\"{d}\"", StringComparison.Ordinal)) > 0
                    && this._demandes.Count == 0)
                {
                    (this.Etat, this._accord) = (Etat.Travaille, false);
                }
            }

            public void Lire(String ligne, DateTime parDefaut)
            {
                var quand = Horodatage(ligne) ?? parDefaut;
                if (quand > this.DernierEvenement) { this.DernierEvenement = quand; }
                if (ligne.Contains("\"response_item\"", StringComparison.Ordinal))
                {
                    if (Etapes.Any(e => ligne.Contains(e, StringComparison.Ordinal))) { this.Continuer(quand); }
                    else if (ligne.Contains("_output\"", StringComparison.Ordinal)) { this.Finir(ligne); }
                    this.LireQuestion(ligne, parDefaut);
                    return;
                }

                if (!ligne.Contains("\"event_msg\"", StringComparison.Ordinal))
                {
                    return;
                }

                if (ligne.Contains("\"type\":\"task_started\"", StringComparison.Ordinal))
                {
                    if (quand > this._derniereEtape) { this._derniereEtape = quand; }
                    this._debutTour = quand;
                    this._tour = Champ(ligne, "turn_id");
                    this._tourTermine = false;
                    (this.Etat, this.Depuis, this._accord) = (Etat.Travaille, quand, false);
                }
                else if (ligne.Contains("_approval_request\"", StringComparison.Ordinal))
                {
                    this.Demander(Etat.Autorisation, ligne, quand); // une commande ou un fichier à accorder
                }
                else if (ligne.Contains("\"type\":\"request_user_input\"", StringComparison.Ordinal))
                {
                    this.Demander(Etat.Attend, ligne, quand);
                }
                else if (ligne.Contains("\"type\":\"turn_aborted\"", StringComparison.Ordinal))
                {
                    this._tourTermine = true;
                    // Tour interrompu : ni réussite ni question, il retourne au repos (une annulation affichait la coche de
                    // fin, relecture de Codex, 25/10).
                    (this.Etat, this.Depuis, this._accord) = (Etat.Repos, quand, false);
                }
                else if (ligne.Contains("\"type\":\"task_complete\"", StringComparison.Ordinal))
                {
                    this._tourTermine = true;
                    // Un tour qui finit sur une question attend l'utilisateur.
                    var question = Regex.Match(ligne, "\"last_agent_message\":\"((?:[^\"\\\\]|\\\\.)*)\"");
                    var texte = question.Success ? ChaineJson(question.Groups[1].Value).TrimEnd('*', '_', ' ', ')', '»', '"', '\n') : "";
                    (this.Etat, this.Depuis, this._accord) = (texte.EndsWith('?') ? Etat.Attend : Etat.Fini, quand, false);
                }
                else if (Reprise.Any(r => ligne.Contains(r, StringComparison.Ordinal)))
                {
                    this.Continuer(quand);
                }
                else if (ligne.Contains("\"type\":\"item_completed\"", StringComparison.Ordinal) || ligne.Contains("_end\"", StringComparison.Ordinal))
                {
                    this.Finir(ligne);
                }
            }

            private void LireQuestion(String ligne, DateTime parDefaut)
            {
                if (ligne.Contains("\"type\":\"function_call\"", StringComparison.Ordinal)
                    && ligne.Contains("\"name\":\"request_user_input_async\"", StringComparison.Ordinal)
                    && AppelId().Match(ligne) is { Success: true } appel)
                {
                    var quand = Horodatage(ligne) ?? parDefaut;
                    for (var rang = 0; rang < NombreQuestions(ligne); rang++)
                    {
                        this._questions[(appel.Groups[1].Value, rang)] = quand;
                    }
                }
                else if (this._questions.Count > 0 && ligne.Contains(MarqueReponse, StringComparison.Ordinal))
                {
                    foreach (var (repondu, rang) in Repondues(ligne))
                    {
                        // Sans rang lu : tout l'appel.
                        foreach (var cle in this._questions.Keys.Where(k => k.Appel == repondu && (rang is null || k.Rang == rang)).ToList())
                        {
                            this._questions.Remove(cle);
                        }
                    }
                }
            }

            // Nombre de questions d'un appel (arguments.questions) ; 1 si illisible.
            private static Int32 NombreQuestions(String ligne)
            {
                try
                {
                    using var doc = JsonDocument.Parse(ligne);
                    if (doc.RootElement.GetProperty("payload").GetProperty("arguments").GetString() is not { } texte)
                    {
                        return 1;
                    }

                    using var arguments = JsonDocument.Parse(texte);
                    return arguments.RootElement.TryGetProperty("questions", out var q) && q.ValueKind == JsonValueKind.Array
                        ? Math.Max(1, q.GetArrayLength()) : 1;
                }
                catch (Exception)
                {
                    return 1;
                }
            }

            private const String MarqueReponse = "<send_user_message_question_reply>";

            // call_id répondus par une ligne : seulement un message de l'utilisateur dont le texte commence par la balise
            // de réponse, et seulement les questionItemId de son tableau JSON (["request_user_input_async", call_id, rang]).
            // Une citation ailleurs (sortie d'outil, message de l'assistant, journal relu) ne ferme rien.
            private static List<(String Appel, Int32? Rang)> Repondues(String ligne)
            {
                var appels = new List<(String, Int32?)>();
                try
                {
                    using var doc = JsonDocument.Parse(ligne);
                    if (!doc.RootElement.TryGetProperty("payload", out var p) || p.ValueKind != JsonValueKind.Object
                        || !p.TryGetProperty("type", out var t) || t.GetString() != "message"
                        || !p.TryGetProperty("role", out var r) || r.GetString() != "user"
                        || !p.TryGetProperty("content", out var contenu) || contenu.ValueKind != JsonValueKind.Array)
                    {
                        return appels;
                    }

                    foreach (var c in contenu.EnumerateArray())
                    {
                        var texte = c.ValueKind == JsonValueKind.Object && c.TryGetProperty("text", out var x) && x.ValueKind == JsonValueKind.String
                            ? (x.GetString() ?? "").TrimStart() : "";
                        if (!texte.StartsWith(MarqueReponse, StringComparison.Ordinal))
                        {
                            continue;
                        }

                        var corps = texte[MarqueReponse.Length..];
                        var finBalise = corps.IndexOf("</send_user_message_question_reply>", StringComparison.Ordinal);
                        using var reponses = JsonDocument.Parse(finBalise >= 0 ? corps[..finBalise] : corps);
                        foreach (var item in reponses.RootElement.EnumerateArray())
                        {
                            if (item.TryGetProperty("questionItemId", out var id) && id.GetString() is { } cleTexte)
                            {
                                using var cle = JsonDocument.Parse(cleTexte);
                                if (cle.RootElement.ValueKind == JsonValueKind.Array && cle.RootElement.GetArrayLength() >= 2
                                    && cle.RootElement[0].GetString() == "request_user_input_async" && cle.RootElement[1].GetString() is String appel)
                                {
                                    appels.Add((appel, cle.RootElement.GetArrayLength() >= 3 && cle.RootElement[2].ValueKind == JsonValueKind.Number
                                        ? cle.RootElement[2].GetInt32() : null));
                                }
                            }
                        }
                    }
                }
                catch (Exception)
                {
                    // ligne d'un autre format : rien de répondu
                }

                return appels;
            }

            [GeneratedRegex("\"call_id\":\"(call_[A-Za-z0-9]+)\"")]
            private static partial Regex AppelId();

        }
    }
}
