namespace Loupedeck.TrinitePlugin
{
    using System;
    using System.Globalization;
    using System.Linq;
    using System.Text.Json;
    using System.Text.RegularExpressions;

    public enum IssueQuota { Lu, PortInjoignable, PageAbsente, SansResultat, SettingsIntrouvable, ModelsIntrouvable, Repris, Illisible }

    // Quota d'Antigravity lu sur son écran, comme un humain : sa page Settings › Models, par son port de débogage (9227).
    // Aucun appel à son moteur (language_server) : son jeton interne n'est jamais lu ni utilisé (risque pour le compte).
    public static class QuotaAntigravity
    {
        // Page Models ou boîte « View Usage » déjà ouverte par l'utilisateur (ou par la touche de quota) : lue sans rien toucher ;
        // sinon null.
        private const String Passif = """
            (() => {
              const dansVue = r => r.width > 0 && r.height > 0 && r.right > 0 && r.bottom > 0
                && r.left < window.innerWidth && r.top < window.innerHeight;
              const masque = e => {
                for (let p = e; p; p = p.parentElement) {
                  const c = getComputedStyle(p);
                  if (p.hidden || p.hasAttribute('data-closed') || p.hasAttribute('inert')
                    || p.getAttribute('aria-hidden') === 'true' || c.display === 'none'
                    || c.visibility === 'hidden' || c.visibility === 'collapse'
                    || c.contentVisibility === 'hidden' || Number(c.opacity) === 0) return true;
                }
                return false;
              };
              const visible = e => !masque(e) && [...e.getClientRects()].some(dansVue);
              const texteVisible = (racine, role) => {
                const morceaux = [], textes = document.createTreeWalker(racine, NodeFilter.SHOW_TEXT);
                for (let n = textes.nextNode(); n; n = textes.nextNode()) {
                  const e = n.parentElement;
                  if (!n.nodeValue.trim() || e.closest(role) !== racine || masque(e)) continue;
                  const r = document.createRange(); r.selectNodeContents(n);
                  if ([...r.getClientRects()].some(dansVue)) morceaux.push(n.nodeValue.trim());
                }
                return morceaux.join('\n');
              };
              const d = [...document.querySelectorAll('[role=dialog]')].find(x => visible(x)
                && [...x.querySelectorAll('button')].some(b => visible(b) && (b.innerText || '').trim() === 'Models'));
              if (d) {
                const t = texteVisible(d, '[role=dialog]');
                if (t.includes('Models & Usage') && t.includes('%')) return t;
              }
              const s = document.querySelector('[data-testid=model-selector-trigger]');
              if (!s || s.getAttribute('aria-expanded') !== 'true' || !visible(s)) return null;
              const candidats = [...document.querySelectorAll('[role=menu]')].filter(visible)
                .map(m => texteVisible(m, '[role=menu]'))
                .filter(t => /\b\d{1,3}(?:[.,]\d+)?\s*%/.test(t) && (/\bLimit\s+Remaining\b/i.test(t)
                  || (/\bUsage\b/i.test(t) && /\b(?:Weekly|5\s*h)\s+limit\b/i.test(t))));
              return candidats.length === 1 ? candidats[0] : null;
            })()
            """;

        // Ouvre Settings › Models, lit le texte, puis rend la vue d'origine (retour arrière, puis Fermer sur SON dialogue).
        // Lit la fenêtre des réglages si elle est déjà ouverte, sans rien toucher ; si l'utilisateur clique ou tape pendant le
        // relevé, le script renonce à tout rangement : la vue est à lui ; de même si le pad ouvre une conversation pendant ce temps (ses clics
        // ne sont pas des événements « de confiance » : il pose window.__nexusRepris). Mêmes gestes que le relevé du relais.
        // Rend le texte lu, sinon { echec } : « settings » (bouton absent), « models » (page Models introuvable ou sans
        // quota), « repris » (l'utilisateur a repris la main).
        private const String Actif = """
            (async () => {
              const pause = ms => new Promise(r => setTimeout(r, ms));
              // La fenêtre des réglages (celle qui porte l'onglet Models), jamais le premier dialogue venu : une notification
              // « Conversation Archived … Undo » est aussi un [role=dialog] qui reste dans le DOM (constaté le 26/10).
              const dialogue = () => [...document.querySelectorAll('[role=dialog]')].find(d => [...d.querySelectorAll('button')].some(b => (b.innerText || '').trim() === 'Models'));
              const nom = b => (b.getAttribute('aria-label') || b.innerText || '').trim();
              const deja = dialogue();
              if (deja) { const t = deja.innerText || ''; return t.includes('Models & Usage') && t.includes('%') ? t : { echec: 'models' }; }
              const reglages = [...document.querySelectorAll('button, [role=button]')].find(b => nom(b) === 'Settings');
              if (!reglages) return { echec: 'settings' };
              window.__nexusRepris = false;
              let reprisDom = false;
              const repris = e => { if (e.isTrusted) reprisDom = true; };
              const utilisateurVu = () => reprisDom || window.__nexusRepris === true;
              const evenements = ['pointerdown', 'keydown', 'wheel'];
              evenements.forEach(e => window.addEventListener(e, repris, true));
              try {
                const origine = location.href;
                reglages.click();
                for (let i = 0; i < 20 && !dialogue() && !utilisateurVu(); i++) await pause(150);
                const sien = dialogue();
                let lu = null;
                const onglet = sien && [...sien.querySelectorAll('button')].find(b => (b.innerText || '').trim() === 'Models');
                if (onglet && !utilisateurVu()) {
                  onglet.click();
                  for (let i = 0; i < 30 && !lu && !utilisateurVu(); i++) { const t = dialogue()?.innerText; if (t && t.includes('Models & Usage') && t.includes('%')) lu = t; else await pause(150); }
                }
                if (utilisateurVu()) return lu ?? { echec: 'repris' };
                for (let i = 0; i < 4 && location.href !== origine && !utilisateurVu(); i++) { history.back(); await pause(300); }
                const reste = dialogue();
                if (!utilisateurVu() && reste && (reste === sien || (reste.innerText || '').includes('Models & Usage')))
                  [...reste.querySelectorAll('button')].find(b => nom(b) === 'Close')?.click();
                return lu ?? { echec: utilisateurVu() ? 'repris' : 'models' };
              } finally {
                evenements.forEach(e => window.removeEventListener(e, repris, true));
              }
            })()
            """;

        // Issue de la dernière lecture active (page ouverte un instant) : rien n'est retenté plus vite pour autant (au plus
        // un essai par quart d'heure, Antigravity ouvert : Etats). Un port injoignable ne coûte qu'une connexion refusée.
        public static IssueQuota Derniere { get; private set; } = IssueQuota.Lu;

        private static readonly Object VerrouIssue = new();

        // ouvrir : la page peut être ouverte un instant ; sinon seulement lue si l'utilisateur l'a déjà sous les yeux.
        public static Quota? Lire(Boolean ouvrir)
        {
            var texte = Cdp.Evaluer(Cdp.PortAntigravity, ouvrir ? Actif : Passif, out var cdp, attente: 10);
            if (texte is not { ValueKind: JsonValueKind.String } t)
            {
                if (ouvrir)
                {
                    Noter(Issue(cdp, texte));
                }

                return null;
            }

            var modele = Cdp.Evaluer(Cdp.PortAntigravity, Js.ModeleAntigravity, attente: 1);
            var nom = modele is { ValueKind: JsonValueKind.String } m ? m.GetString() : null;
            var quota = Analyser(t.GetString(), nom);
            if (ouvrir)
            {
                Noter(quota is null ? IssueQuota.Illisible : IssueQuota.Lu);
            }

            // Une archive n'a pas de sélecteur : conserver alors la dernière sélection réellement observée.
            // Un nouveau libellé présent mais inconnu efface cette sélection et reprend le maximum historique.
            return nom is null && quota is not null && Garde(out _)?.GroupeSelectionne is String dernier
                ? Actuel(quota with { GroupeSelectionne = dernier }, DateTime.UtcNow) : quota;
        }

        // Cause d'une lecture active sans texte : côté CDP (port, page de l'appli, script muet), sinon ce que le script a
        // rendu (bouton Settings absent, page Models introuvable, relevé repris par l'utilisateur).
        public static IssueQuota Issue(IssueCdp cdp, JsonElement? reponse) => cdp switch
        {
            IssueCdp.PortInjoignable => IssueQuota.PortInjoignable,
            IssueCdp.PageAbsente => IssueQuota.PageAbsente,
            IssueCdp.SansResultat => IssueQuota.SansResultat,
            _ => reponse is { ValueKind: JsonValueKind.Object } r && r.TryGetProperty("echec", out var e) && e.ValueKind == JsonValueKind.String
                ? e.GetString() switch
                {
                    "settings" => IssueQuota.SettingsIntrouvable,
                    "repris" => IssueQuota.Repris,
                    _ => IssueQuota.ModelsIntrouvable,
                }
                : IssueQuota.ModelsIntrouvable,
        };

        public static String Message(IssueQuota issue) => issue switch
        {
            IssueQuota.Lu => "quota lu",
            IssueQuota.PortInjoignable => $"port de débogage {Cdp.PortAntigravity} injoignable (Antigravity lancé sans lui)",
            IssueQuota.PageAbsente => $"page d'Antigravity absente du port {Cdp.PortAntigravity}",
            IssueQuota.SansResultat => "page d'Antigravity sans réponse au relevé (délai dépassé ou erreur dans la page)",
            IssueQuota.SettingsIntrouvable => "bouton Settings introuvable dans la page",
            IssueQuota.ModelsIntrouvable => "page Settings › Models introuvable ou sans quota",
            IssueQuota.Repris => "relevé interrompu : l'utilisateur a repris la main",
            _ => "texte de la page Models illisible pour le quota",
        };

        // Ligne de journal d'un changement d'issue seulement : 25 avertissements identiques en 7 jours, un par quart
        // d'heure, pour une même cause (13/12) ; un retour à la normale est noté une fois. Null : rien de nouveau.
        public static String? Signal(IssueQuota avant, IssueQuota apres) => avant == apres ? null
            : apres == IssueQuota.Lu ? $"Antigravity : lecture active du quota rétablie (avant : {Message(avant)})"
            : $"Antigravity : lecture active du quota impossible : {Message(apres)}";

        private static void Noter(IssueQuota issue)
        {
            String? ligne;
            lock (VerrouIssue)
            {
                ligne = Signal(Derniere, issue);
                Derniere = issue;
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

        // Chiffres ASCII seulement : \d accepte tous les chiffres Unicode, que Double.Parse refuse (FormatException relevée par
        // Codex, 27/10).
        private static readonly Regex Pourcentage = new(@"^([0-9]{1,3}(?:[.,][0-9]{1,6})?)\s*%(?:\s+left)?$", RegexOptions.IgnoreCase);

        // « …, it will fully refresh in 4 days, 23 hours. » → délai avant la remise à zéro de la fenêtre.
        private static readonly Regex Remise = new(@"(?:refresh(?:es)?|resets?)\s+in\s+(.+?)\.?$", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        // Nombre entier (jamais un morceau de nombre plus long : « 1000000 seconds » n'est pas « 000000 seconds »).
        private static readonly Regex Morceau = new(@"(?<![0-9])([0-9]+)\s*(days?|hours?|minutes?|seconds?|[dhms])(?![A-Za-z])", RegexOptions.IgnoreCase);

        // Une fenêtre dure au plus une semaine : au-delà de 8 jours, un délai (une composante ou leur somme) est un texte
        // abîmé ; tout le délai est alors ignoré (pas d'heure de remise à zéro, la part lue reste), sans calcul qui déborde.
        private static readonly Int64 Plafond = (Int64)TimeSpan.FromDays(8).TotalSeconds;

        public static TimeSpan? Delai(String ligne)
        {
            if (Remise.Match(ligne) is not { Success: true } m)
            {
                return null;
            }

            Int64 secondes = 0;
            var lu = false;
            foreach (Match p in Morceau.Matches(m.Groups[1].Value))
            {
                var unite = Char.ToLowerInvariant(p.Groups[2].Value[0]) switch
                {
                    'd' => 86400L,
                    'h' => 3600L,
                    'm' => 60L,
                    _ => 1L,
                };
                if (!Int64.TryParse(p.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n > Plafond / unite
                    || (secondes += n * unite) > Plafond)
                {
                    return null;
                }

                lu = true;
            }

            var reste = Morceau.Replace(m.Groups[1].Value, "");
            return lu && Regex.IsMatch(reste, @"^(?:\s|,|\.|\band\b)*$", RegexOptions.IgnoreCase)
                ? TimeSpan.FromSeconds(secondes) : null;
        }

        // Texte de la page (« Gemini Models », « Five Hour Limit Remaining », « … refresh in 2 hours, 42 minutes. »,
        // « 34% »…) → chaque groupe de modèles, sa part utilisée et son heure de remise à zéro par fenêtre ; jauge : le
        // groupe le plus entamé de chaque fenêtre ; null si rien n'est lisible.
        public static String? FamilleModele(String? modele)
        {
            if (String.IsNullOrWhiteSpace(modele)) { return null; }
            if (Regex.IsMatch(modele, @"\bGemini\s*(?:[0-9.]+\s*)?Argon\b", RegexOptions.IgnoreCase)) { return "argon"; }
            if (Regex.IsMatch(modele, @"\bGemini(?:\b|[0-9])", RegexOptions.IgnoreCase)) { return "gemini"; }
            return Regex.IsMatch(modele, @"\b(?:Claude|GPT|OpenAI)\b", RegexOptions.IgnoreCase) ? "claude-gpt" : null;
        }

        public static Quota? Analyser(String? texte, String? modele = null)
        {
            var groupes = new System.Collections.Generic.List<GroupeQuota>();
            TimeSpan? delai = null;
            Boolean? cinq = null;
            Double? restant = null;
            var pourcentages = 0;
            var groupe = false;
            var argon = false;
            var principal = false;
            String? famille = null;
            var premiereFenetre = true;
            Double? avantFenetre = null;
            var valeursAvant = 0;
            String? fragmentsDelai = null;
            var maintenant = DateTime.UtcNow;
            void Terminer()
            {
                if (cinq is Boolean fenetre && restant is Double valeur)
                {
                    groupes.Add(new(fenetre, 1 - valeur / 100, delai is TimeSpan attente ? maintenant + attente : null, principal, famille));
                }
                cinq = null;
                restant = null;
                pourcentages = 0;
                delai = null;
                fragmentsDelai = null;
            }
            // Les libellés et valeurs peuvent être dans plusieurs nœuds DOM, ou sur une même ligne visuelle.
            var lignes = Regex.Replace(texte ?? "", @"\b(?:Gemini(?:\s*[0-9.]+)?\s*(?:Models|Argon)|Claude\s+and\s+GPT\s+models)\b",
                m => "\n" + Regex.Replace(m.Value, @"\s+", " ") + "\n", RegexOptions.IgnoreCase);
            lignes = Regex.Replace(lignes, @"\b(?:Five\s+Hour\s+Limit\s+Remaining|Weekly\s+Limit(?:\s+Remaining)?|5\s*h\s+limit)\b",
                m => "\n" + Regex.Replace(m.Value, @"\s+", " ") + "\n", RegexOptions.IgnoreCase);
            lignes = Regex.Replace(lignes, @"(?<![0-9.,])([0-9]{1,3}(?:[.,][0-9]{1,6})?)\s*%(?:\s+left)?", m => "\n" + Regex.Replace(m.Value, @"\s+", " ") + "\n", RegexOptions.IgnoreCase);
            lignes = Regex.Replace(lignes, @"(?:refresh(?:es)?|resets?)\s+in\b", m => Regex.Replace(m.Value, @"\s+", " "), RegexOptions.IgnoreCase);
            foreach (var ligne in lignes.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0))
            {
                if (Regex.IsMatch(ligne, @"^(?:Gemini(?:\s*[0-9.]+)?\s*(?:Models|Argon)|Claude and GPT models)$", RegexOptions.IgnoreCase))
                {
                    Terminer();
                    groupe = true;
                    argon = ligne.EndsWith("Argon", StringComparison.OrdinalIgnoreCase);
                    principal = !argon && Regex.IsMatch(ligne, @"^Gemini(?:\s*[0-9.]+)?\s*Models$", RegexOptions.IgnoreCase);
                    famille = argon ? "argon" : principal ? "gemini" : "claude-gpt";
                    premiereFenetre = true;
                    avantFenetre = null;
                    valeursAvant = 0;
                }
                else if (ligne.Equals("Five Hour Limit Remaining", StringComparison.OrdinalIgnoreCase)
                    || ligne.Equals("5h limit", StringComparison.OrdinalIgnoreCase)
                    || ligne.Equals("5 h limit", StringComparison.OrdinalIgnoreCase)
                    || ligne.Equals("Weekly Limit Remaining", StringComparison.OrdinalIgnoreCase)
                    || ligne.Equals("Weekly limit", StringComparison.OrdinalIgnoreCase))
                {
                    Terminer();
                    if (groupe)
                    {
                        cinq = ligne.StartsWith("Five", StringComparison.OrdinalIgnoreCase) || ligne.StartsWith('5');
                        // Le petit groupe Argon expose sa part avant son unique libellé hebdomadaire. Ce tampon
                        // appartient seulement à ce groupe, avant sa première fenêtre ; aucune valeur empruntée ailleurs.
                        if (argon && premiereFenetre && cinq == false && valeursAvant == 1)
                        {
                            restant = avantFenetre;
                            pourcentages = 1;
                        }
                        premiereFenetre = false;
                    }
                    avantFenetre = null;
                    valeursAvant = 0;
                }
                else if (cinq is not null && Regex.IsMatch(ligne, @"(?:refresh(?:es)?|resets?)\s+in(?:\s|$)", RegexOptions.IgnoreCase))
                {
                    fragmentsDelai = ligne;
                    delai = Delai(fragmentsDelai); // délai abîmé : part gardée, sans heure de remise inventée
                }
                else if (cinq is not null && fragmentsDelai is not null && Morceau.IsMatch(ligne)
                    && Regex.IsMatch(Morceau.Replace(ligne, ""), @"^(?:\s|,|\.|\band\b)*$", RegexOptions.IgnoreCase))
                {
                    fragmentsDelai += " " + ligne;
                    delai = Delai(fragmentsDelai);
                }
                else if ((cinq is not null || (argon && premiereFenetre)) && Pourcentage.Match(ligne) is { Success: true } m)
                {
                    // Au-delà de 100 % restants : texte abîmé, ignoré (une part négative faussait la jauge ; FsCheck, 27/10).
                    var valeur = Double.Parse(m.Groups[1].Value.Replace(',', '.'), CultureInfo.InvariantCulture);
                    if (cinq is not null) { restant = ++pourcentages == 1 && valeur <= 100 ? valeur : null; }
                    else { avantFenetre = ++valeursAvant == 1 && valeur <= 100 ? valeur : null; }
                }
                else if (cinq is not null) { Terminer(); } // texte étranger : aucune association avec la valeur suivante
                else { avantFenetre = null; valeursAvant = 0; } // aucune mise en réserve à travers un texte étranger
            }
            Terminer();

            return groupes.Count == 0 ? null : Actuel(new(null, null) { Groupes = groupes, GroupeSelectionne = FamilleModele(modele) }, maintenant);
        }
    }
}
