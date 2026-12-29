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

    // Antigravity : conversations par son API officielle (sidecar du connecteur), état des hooks.
    public sealed partial class Observateur
    {
        // Antigravity : ses conversations (API officielle, publiée par le sidecar) + état des hooks par conversation. Les chats du relais
        // sont aussi connus par le relais lui-même (topics/<sujet>/agy.json) : la barre ne les montre plus quand sa
        // section Projects est repliée (24/10), ils restent vus tant qu'ils travaillent ou attendent.
        private IEnumerable<Conversation> Antigravity()
        {
            var sujets = SujetsAgy();
            var vues = new HashSet<String>();
            foreach (var (id, titre, activite, _) in this._lignesAgy)
            {
                vues.Add(id);
                var relais = TitreDuRelais(titre) || sujets.ContainsKey(id);
                var sujet = relais && sujets.TryGetValue(id, out var s) ? s : (relais ? "NexusRelay" : null);
                var source = relais && sujet is not null ? SourcePourSujet(sujet, 0) : -1;
                if (this.ConversationAgy(id, relais ? "Relais · " + sujet : titre, activite, relais, source) is { } c)
                {
                    yield return c;
                }
            }

            foreach (var (id, sujet) in sujets)
            {
                if (vues.Add(id))
                {
                    var source = SourcePourSujet(sujet, 0);
                    if (this.ConversationAgy(id, "Relais · " + sujet, DateTime.MinValue, true, source) is { } c)
                    {
                        yield return c;
                    }
                }
            }

            // Liste illisible (sidecar arrêté ou désactivé) : les conversations connues par leurs hooks
            // depuis moins de 3 jours restent suivies (travail, question, fin ; Traduire borne chacune), titre de sa note. Avec la barre, elle seule
            // fait foi : une conversation supprimée n'y revient pas.
            if (!this._barreAgyLue)
            {
                foreach (var id in HooksRecents("antigravity", Fenetre)
                    .Where(i => !vues.Contains(i) && ConversationAntigravityPresente(i, ConversationsAgy, AnnotationsAgy)))
                {
                    if (this.ConversationAgy(id, NoteAntigravity(id).Titre ?? "Antigravity", DateTime.MinValue, false) is { Etat: not Etat.Repos } c)
                    {
                        yield return c;
                    }
                }
            }
        }

        private Boolean _barreAgyLue;

        // Sessions dont le hook a écrit depuis « age » (nom du fichier d'état).
        private static IEnumerable<String> HooksRecents(String agent, TimeSpan age)
        {
            var dossier = Path.Combine(DossierEtats, agent);
            if (!Directory.Exists(dossier))
            {
                yield break;
            }

            foreach (var f in new DirectoryInfo(dossier).EnumerateFiles("*.json"))
            {
                if (DateTime.UtcNow - f.LastWriteTimeUtc < age)
                {
                    yield return Path.GetFileNameWithoutExtension(f.Name);
                }
            }
        }

        private Conversation? ConversationAgy(String id, String titre, DateTime activite, Boolean relais, Int32 source = -1)
        {
            var hook = Hook("antigravity", id);
            var etat = hook is { } h ? Traduire(h.Etat, h.Quand, this.FinTourAgy()) : Etat.Repos;
            if (relais && etat is not (Etat.Travaille or Etat.EnFond or Etat.Attend or Etat.Autorisation))
            {
                return null;
            }

            var note = NoteAntigravity(id);
            if (note.Archivee)
            {
                return null; // archivée dans Antigravity : ni montrée ni comptée
            }

            var depuis = hook?.Quand ?? activite;
            var vu = this.Vu(2, id, depuis) || note.Vue > depuis;
            var regardee = (etat is Etat.Fini or Etat.Erreur && (vu || relais)) || (etat == Etat.Attend && vu); // question vue : « ? » effacé
            titre = !relais && note.Titre is { Length: > 0 } renomme ? renomme : titre;
            return new(2, id, titre, regardee ? Etat.Repos : etat, depuis, activite == DateTime.MinValue ? depuis : activite, vu, relais, source);
        }

        // Un tour d'Antigravity meurt avec son appli, sans hook de fin : un « run » plus ancien que le lancement actuel
        // (ou appli fermée) est fini. Une demande du relais livrée puis coupée par un redémarrage d'Antigravity montrait
        // « au travail » et l'échange Claude → Antigravity pendant 2 h, sans rien dans l'appli (14/11).
        private DateTime? FinTourAgy()
        {
            if (!this.LanceeMaintenant(2))
            {
                return DateTime.MaxValue;
            }

            try
            {
                return this._lancees[2]?.StartTime.ToUniversalTime();
            }
            catch (Exception)
            {
                return null; // heure illisible : le hook seul fait foi
            }
        }

        // Dernière vue de la conversation notée par Antigravity lui-même (annotations/<id>.pbtxt, last_user_view_time) :
        // vue aussi quand UI Automation ne lit pas la sélection (fenêtre fermée dans la zone de notification).
        private static String AnnotationsAgy => Path.Combine(Maison, ".gemini", "antigravity", "annotations");

        private static String ConversationsAgy => Path.Combine(Maison, ".gemini", "antigravity", "conversations");

        // Une conversation supprimée dans Antigravity perd ses fiches (.db, .pb, .pbtxt), mais garde son fichier de hook :
        // sans liste du sidecar, elle ne doit pas revenir en « Fini·alerte » pendant 12 h (02/12).
        internal static Boolean ConversationAntigravityPresente(String id, String dossierConversations, String dossierAnnotations) =>
            (!Directory.Exists(dossierConversations) && !Directory.Exists(dossierAnnotations))
            || File.Exists(Path.Combine(dossierConversations, id + ".db"))
            || File.Exists(Path.Combine(dossierConversations, id + ".pb"))
            || File.Exists(Path.Combine(dossierAnnotations, id + ".pbtxt"));

        // Note entière : dernière vue, titre donné par l'utilisateur (renommage), archivée.
        private static (DateTime Vue, String? Titre, Boolean Archivee) NoteAntigravity(String id)
        {
            try
            {
                var f = Path.Combine(AnnotationsAgy, id + ".pbtxt");
                if (!File.Exists(f))
                {
                    return (DateTime.MinValue, null, false);
                }

                using var flux = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var lecteur = new StreamReader(flux);
                return LireNoteAgy(lecteur.ReadToEnd());
            }
            catch (Exception)
            {
                return (DateTime.MinValue, null, false); // fichier en cours d'écriture : relu au tour suivant
            }
        }

        internal static (DateTime Vue, String? Titre, Boolean Archivee) LireNoteAgy(String? pbtxt)
        {
            // Champs sur une ligne (« title:"…" archived:true last_user_view_time:{…} »), texte en UTF-8 brut.
            var titre = Regex.Match(pbtxt ?? "", "(?<![a-z_])title\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
            var archivee = Regex.IsMatch(pbtxt ?? "", "(?<![a-z_])archived\\s*:\\s*true\\b");
            return (DerniereVueAgy(pbtxt), titre.Success ? TextePbtxt(titre.Groups[1].Value) : null, archivee);
        }

        // Échappements du format texte de protobuf : \" \\ \n \t et octets en octal (\303\251), recomposés en UTF-8.
        internal static String TextePbtxt(String brut)
        {
            var octets = new List<Byte>();
            for (var i = 0; i < brut.Length; i++)
            {
                if (brut[i] != '\\' || i + 1 >= brut.Length)
                {
                    var paire = Char.IsHighSurrogate(brut[i]) && i + 1 < brut.Length;
                    octets.AddRange(Encoding.UTF8.GetBytes(brut.Substring(i, paire ? 2 : 1)));
                    i += paire ? 1 : 0;
                    continue;
                }

                var c = brut[++i];
                if (c is >= '0' and <= '7')
                {
                    var n = 0;
                    var j = 0;
                    for (; j < 3 && i + j < brut.Length && brut[i + j] is >= '0' and <= '7'; j++)
                    {
                        n = n * 8 + (brut[i + j] - '0');
                    }

                    octets.Add((Byte)n);
                    i += j - 1;
                    continue;
                }

                octets.AddRange(Encoding.UTF8.GetBytes(c switch { 'n' => "\n", 't' => "\t", 'r' => "\r", _ => c.ToString() }));
            }

            return Encoding.UTF8.GetString(octets.ToArray());
        }

        internal static DateTime DerniereVueAgy(String? pbtxt)
        {
            var m = Regex.Match(pbtxt ?? "", @"last_user_view_time\s*:?\s*\{\s*seconds\s*:\s*(\d+)(?:\s+nanos\s*:\s*(\d+))?");
            if (!m.Success)
            {
                return DateTime.MinValue;
            }

            var quand = DateTimeOffset.FromUnixTimeSeconds(Int64.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).UtcDateTime;
            return m.Groups[2].Success ? quand.AddTicks(Int64.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) / 100) : quand;
        }

        // Conversations d'Antigravity ouvertes par le relais, par sujet : conversation → sujet.
        private static Dictionary<String, String> SujetsAgy()
        {
            var sujets = new Dictionary<String, String>();
            var dossier = Path.Combine(DossierRelais, "topics");
            foreach (var d in Directory.Exists(dossier) ? Directory.EnumerateDirectories(dossier) : [])
            {
                try
                {
                    var f = Path.Combine(d, "agy.json");
                    if (File.Exists(f))
                    {
                        using var flux = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        using var doc = JsonDocument.Parse(flux);
                        if (doc.RootElement.TryGetProperty("conversation", out var c) && c.GetString() is { Length: > 0 } id)
                        {
                            sujets[id] = Path.GetFileName(d);
                        }
                    }
                }
                catch (Exception)
                {
                    // ce sujet en train d'être écrit par le relais : relu au tour suivant, les autres sont lus
                }
            }

            return sujets;
        }

        private void LireVues()
        {
            lock (this._verrouCdp)
            {
                this.LireVuesSeul();
            }
        }

        private readonly Object _verrouCdp = new(); // le moteur et un geste : jamais une lecture ancienne sur une récente

        private void LireVuesSeul()
        {
            // Antigravity : ses conversations par l'API officielle (publication du sidecar), la vue affichée et le modèle
            // choisi par UI Automation, sans son port de débogage (comme Relay : ses interfaces prévues seulement).
            var lignes = Connecteurs.EvenementsActifs("antigravity") ? LignesAgy(LireTexte(Lanceurs.FichierConversationsAgy), DateTime.UtcNow) : null;
            if (lignes is not null)
            {
                this._lignesAgy = lignes;
            }

            this._barreAgyLue = lignes is not null;
            var agyOuvert = Connecteurs.EvenementsActifs("antigravity") && Uia.FenetrePrincipale(Processus[2]) != IntPtr.Zero;
            this.NoterVueAgy(() => !this.EcranEteint() && PremierPlan() == Processus[2],
                () => agyOuvert ? Uia.ConversationAntigravityAffichee() : null);
            if (agyOuvert && Uia.ModeleAntigravity() is { } modele && this._quotas[2] is { } quota)
            {
                var famille = QuotaAntigravity.FamilleModele(modele);
                if (famille is not null && quota.GroupeSelectionne != famille)
                {
                    var choisi = QuotaAntigravity.Actuel(quota with { GroupeSelectionne = famille }, this._quotaAgyLu);
                    this._quotas[2] = choisi;
                    // Choisir un modèle ne rafraîchit pas les données de consommation : garder leur vraie date.
                    QuotaAntigravity.Garder(choisi, this._quotaAgyLu);
                }
            }
        }

        // Vue par l'utilisateur seulement si Antigravity était devant, écran allumé, à cette lecture même : une vue lue en
        // arrière-plan n'est plus forcément celle qu'il trouve en revenant. À l'heure de la lecture : une question posée depuis,
        // la vue déjà changée, n'a pas été vue.
        internal void NoterVueAgy(Func<Boolean> devant, Func<String?> affichee)
        {
            var (regardee, lue) = (devant(), DateTime.UtcNow);
            this._selectionAgy = affichee();
            if (regardee && this._selectionAgy is { } vue)
            {
                this.MarquerVu(2, vue, lue);
            }
        }

        private static String? LireTexte(String fichier)
        {
            try
            {
                using var flux = new FileStream(fichier, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var lecteur = new StreamReader(flux);
                return lecteur.ReadToEnd();
            }
            catch (Exception)
            {
                return null; // pas encore publié, ou en cours de remplacement : relu au tour suivant
            }
        }

        // {at, conversations:[{id, title, runState, updateTime}]} → lignes de la barre latérale ; null si absente,
        // illisible ou plus vieille que Lanceurs.FraicheurAgy (sidecar arrêté : les hooks seuls font foi, voir Antigravity()).
        internal static List<(String Id, String Titre, DateTime Activite, Boolean Selection)>? LignesAgy(String? json, DateTime maintenant)
        {
            try
            {
                using var doc = JsonDocument.Parse(json ?? "");
                var r = doc.RootElement;
                if (!r.TryGetProperty("at", out var at) || !at.TryGetDateTime(out var lu) || maintenant - lu.ToUniversalTime() > Lanceurs.FraicheurAgy
                    || !r.TryGetProperty("conversations", out var liste) || liste.ValueKind != JsonValueKind.Array)
                {
                    return null;
                }

                var lignes = new List<(String, String, DateTime, Boolean)>();
                foreach (var c in liste.EnumerateArray())
                {
                    if (!c.TryGetProperty("id", out var id) || id.GetString() is not { Length: > 0 } identifiant)
                    {
                        continue;
                    }

                    var titre = c.TryGetProperty("title", out var t) && t.GetString() is { Length: > 0 } nom ? nom : "Antigravity";
                    var activite = c.TryGetProperty("updateTime", out var u) && u.ValueKind == JsonValueKind.String && u.TryGetDateTime(out var quand)
                        ? quand.ToUniversalTime() : DateTime.MinValue;
                    lignes.Add((identifiant, titre, activite, false));
                }

                return lignes;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
