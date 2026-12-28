namespace Loupedeck.TrinitePlugin
{
    using System;
    using System.Diagnostics;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Reflection;
    using System.Text.RegularExpressions;
    using System.Threading;

    // Applis web de la page 2 (Gmail, Agenda, Messages, site), toujours ouvertes AU PREMIER PLAN : leur fenêtre si elle
    // est ouverte ; sinon leur appli installée par Chrome (PWA), sinon une fenêtre d'appli Chrome sans onglets
    // (--app=<url>), sinon le navigateur par défaut. Leur fenêtre ouverte donne aussi les non-lus : le nombre entre
    // parenthèses de son titre (« Boîte de réception (12) - … - Gmail »).
    // Titres : mots qui reconnaissent sa fenêtre (un onglet de Chrome, titré « … - Google Chrome », n'en est pas une).
    // Raccourcis : noms de son raccourci d'appli Chrome (« … --app-id=… », menu Démarrer ou Bureau), qui retrouve l'appli
    // installée sans en figer l'identifiant. (L'id « Gmail » des anciennes applis par défaut de Chrome ouvre un onglet, pas
    // une fenêtre d'appli, 24/10 : sans raccourci, une fenêtre --app.)
    // AuDebut : le titre doit COMMENCER par un de ses mots (le site : « Exemple.org - … ») ; sinon il le contient. Le titre
    // de Gmail contient l'adresse du compte, qui peut contenir le nom du site : la touche du site ramenait Gmail (25/10).
    // Sans titre (site sans titre donné) : sa fenêtre est une fenêtre d'appli de Chrome dont la page est sous l'adresse
    // demandée (Sous), adresse relue par UI Automation (valeur de son document) à chaque appui, avant de la ramener et
    // encore juste avant de la fermer. Le titre
    // d'une page ne commence presque jamais par le nom de son hôte (« Example Domain », « GitHub - … ») : chercher l'hôte
    // dans le titre ne la trouvait jamais (6 s d'attente et une fenêtre de plus à chaque appui), et retenir « la nouvelle
    // fenêtre de Chrome » pouvait prendre une autre appli ouverte entre-temps (relectures de Codex et d'Antigravity, 25/10).
    // Gmail, Agenda et Messages dans une autre langue que leurs Titres : à défaut de titre reconnu, la même lecture d'adresse,
    // sur l'hôte seul (l'agenda s'ouvre sous /calendar/u/0/r, pas sous /calendar/r), 28/12.
    public sealed record AppliWeb(String Url, String[] Titres, String[] Raccourcis, Boolean AuDebut = false)
    {

        // Titres stricts : « … - Gmail » (fenêtre, onglet) et le nom complet de Google Messages pour le Web ; un onglet
        // « (2) Issues · …/nexus-gmail » ou « Questions sur l'API Gmail » allumait une fausse pastille (relecture
        // d'Antigravity, 25/10).
        public static readonly AppliWeb Gmail = new("https://mail.google.com/mail/u/0/#inbox", [" - Gmail"], ["Gmail"]);
        public static readonly AppliWeb Agenda = new("https://calendar.google.com/calendar/r", ["Google Agenda", "Google Calendar"], ["Google Agenda", "Google Calendar"]);
        public static readonly AppliWeb Messages = new("https://messages.google.com/web/conversations", ["Google Messages pour le Web", "Google Messages for web"],
            ["Messages", "Google Messages"]);

        // Site d'une touche ; null sans adresse (touche du site de PC Dashboard pas encore réglée).
        public static AppliWeb? Site(Signet site) => site is { Url: { } url, Nom: { } nom }
            ? new(url, site.Titre is null ? [] : [site.Titre], [nom], AuDebut: true) : null;

        // Au journal, jamais l'adresse entière : ses paramètres peuvent porter un identifiant ou un jeton.
        private String Hote => new Uri(this.Url).Host;

        private static readonly String Local = Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? "";

        // Sa fenêtre ouverte (appli installée ou fenêtre d'appli), zéro sinon : par son titre, ou sans titre donné par
        // l'adresse de sa page.
        public IntPtr Fenetre()
        {
            var fenetres = Uia.Fenetres("chrome");
            var parTitre = fenetres.FirstOrDefault(h => this.Reconnue(Uia.Titre(h)));
            return parTitre != IntPtr.Zero ? parTitre : fenetres.FirstOrDefault(this.ParAdresse);
        }

        // Fenêtre d'appli de Chrome (pas une fenêtre d'onglets, titrée « … - Google Chrome ») dont la page est la sienne. Un
        // site au titre donné n'est cherché que par ce titre.
        private Boolean ParAdresse(IntPtr h) =>
            (this.Titres.Length == 0 || !this.AuDebut)
            && !Uia.Titre(h).EndsWith(" - Google Chrome", StringComparison.Ordinal)
            && Uri.TryCreate(Uia.AdresseDocument(h), UriKind.Absolute, out var page)
            && this.SaPage(page);

        internal Boolean SaPage(Uri page) => this.Titres.Length == 0
            ? Sous(page, new Uri(this.Url))
            : !this.AuDebut && page.GetLeftPart(UriPartial.Authority) == new Uri(this.Url).GetLeftPart(UriPartial.Authority);

        // Une page est sous une adresse : même origine (schéma, hôte, port ; « www. » ignoré, une redirection vers lui ou
        // depuis lui reste le même site) et chemin égal à celui de l'adresse ou en dessous, au segment près. Deux applis sur
        // localhost:3000 et localhost:5173, ou deux dépôts GitHub, ne se confondent pas (contre-relecture de Codex, 25/10).
        // Une requête ou un fragment donnés dans l'adresse désignent une ressource : ils doivent être identiques
        // (« ?id=alpha » n'est pas « ?id=beta », « #/document/alpha » n'est pas « #/document/beta »).
        public static Boolean Sous(Uri page, Uri adresse)
        {
            if (!String.Equals(page.Scheme, adresse.Scheme, StringComparison.OrdinalIgnoreCase) || page.Port != adresse.Port
                || !String.Equals(SansWww(page.Host), SansWww(adresse.Host), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if ((adresse.Query.Length > 0 && page.Query != adresse.Query) || (adresse.Fragment.Length > 0 && page.Fragment != adresse.Fragment))
            {
                return false;
            }

            var cible = adresse.AbsolutePath.TrimEnd('/');
            var chemin = page.AbsolutePath;
            return cible.Length == 0 || chemin.Equals(cible, StringComparison.Ordinal) || chemin.StartsWith(cible + "/", StringComparison.Ordinal);
        }

        private static String SansWww(String hote) => hote.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? hote[4..] : hote;

        // Espaces unifiées des deux côtés : Google Messages écrit « Google Messages pour le Web » avec des espaces insécables
        // (U+00A0) ; sans cela sa fenêtre n'était jamais reconnue et chaque appui en rouvrait une (25/10).
        // Une fenêtre de Gmail n'est jamais une autre appli : l'objet du mail ouvert peut citer « Google Agenda » (28/12).
        internal Boolean Reconnue(String titre)
        {
            var lu = Espaces(titre);
            return !lu.EndsWith(" - Google Chrome", StringComparison.Ordinal)
                && (ReferenceEquals(this, Gmail) || !lu.EndsWith(" - Gmail", StringComparison.Ordinal))
                && this.Titres.Select(Espaces).Any(t => this.AuDebut
                ? lu.StartsWith(t, StringComparison.OrdinalIgnoreCase)
                : lu.Contains(t, StringComparison.OrdinalIgnoreCase));
        }

        private static String Espaces(String texte) => Regex.Replace(texte ?? "", @"\s", " ");

        // Titre de la boîte de réception de Gmail, le seul qui donne ses non-lus : avec un mail ouvert, le titre est l'objet du
        // mail (« Facture (2026) - … »), et l'absence de nombre n'y veut pas dire « aucun non-lu » (28/12).
        private static readonly Regex Reception = new(
            @"^(?:Gmail - )?(?:Boîte de réception|Inbox|Posteingang|Recibidos|Posta in arrivo|Caixa de entrada|Postvak IN)(?: \(([0-9][0-9 .,]*)\))? - \S+@\S+ - Gmail",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // Non-lus dans le titre de sa fenêtre (sans nombre : 0) ; null si elle n'est pas ouverte, ou si Gmail montre autre chose
        // que sa boîte de réception.
        public Int32? NonLus(System.Collections.Generic.IEnumerable<String> titres)
        {
            var siens = titres.Where(this.Reconnue).Select(Espaces);
            return ReferenceEquals(this, Gmail)
                ? siens.Select(t => Reception.Match(t)).FirstOrDefault(m => m.Success) is { } boite ? Nombre(boite.Groups[1].Value) : null
                : siens.FirstOrDefault() is { } titre ? Nombre(Regex.Match(titre, @"\((\d+)\)").Groups[1].Value) : null;
        }

        // Séparateurs de milliers ignorés ; 0 sans nombre, ou s'il est trop grand pour être un compte.
        private static Int32 Nombre(String lu) =>
            Int32.TryParse(Regex.Replace(lu, "[^0-9]", ""), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;

        // Au premier plan : sa fenêtre, sinon lancée puis attendue (6 s au plus) et passée devant ; déjà devant, fermée.
        public void Ouvrir()
        {
            var fenetre = this.Fenetre();
            if (fenetre != IntPtr.Zero && !this.Reconnue(Uia.Titre(fenetre)) && !this.ParAdresse(fenetre))
            {
                // Identité revérifiée juste avant d'agir (sa page a pu changer depuis) : refusée, cette fenêtre n'est ni
                // fermée ni ramenée, la page demandée est ouverte.
                fenetre = IntPtr.Zero;
            }

            if (Gestes.FermerSiDevant(fenetre))
            {
                return; // déjà devant : le deuxième appui la ferme
            }

            if (fenetre == IntPtr.Zero)
            {
                this.Lancer();
                for (var i = 0; i < 30 && (fenetre = this.Fenetre()) == IntPtr.Zero; i++)
                {
                    Thread.Sleep(200);
                }
            }

            if (fenetre != IntPtr.Zero)
            {
                Gestes.Devant(fenetre);
            }
            else
            {
                PluginLog.Warning($"{this.Hote} : fenêtre pas reconnue en 6 s (laissée où elle s'est ouverte)");
            }
        }

        private void Lancer()
        {
            var chrome = new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Local }
                .Select(d => Path.Combine(d, "Google", "Chrome", "Application", "chrome.exe")).FirstOrDefault(File.Exists);
            try
            {
                if (chrome is null)
                {
                    UserApplication.Start(new ProcessStartInfo(this.Url), () => { });
                }
                else if (this.Raccourci() is { } raccourci)
                {
                    UserApplication.Start(new ProcessStartInfo(raccourci), () => { });
                }
                else
                {
                    UserApplication.Start(new ProcessStartInfo(chrome) { Arguments = UserApplication.ArgumentString($"--app={this.Url}") }, () => { });
                }
            }
            catch (Exception e)
            {
                PluginLog.Error(e, $"ouverture de {this.Hote}");
            }
        }

        // Raccourci d'appli Chrome (« … --app-id=… ») à son nom, dans le menu Démarrer ou sur le Bureau.
        private String? Raccourci()
        {
            var dossiers = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            };
            return dossiers.Where(Directory.Exists)
                .SelectMany(d => Directory.EnumerateFiles(d, "*.lnk", SearchOption.AllDirectories))
                .Where(f => this.Raccourcis.Any(n => String.Equals(Path.GetFileNameWithoutExtension(f), n, StringComparison.OrdinalIgnoreCase)))
                .FirstOrDefault(f => Arguments(f).Contains("--app-id=", StringComparison.Ordinal));
        }

        // Arguments d'un raccourci Windows (WScript.Shell, présent sur tout Windows) ; vide si illisible.
        private static String Arguments(String lnk)
        {
            try
            {
                return Type.GetTypeFromProgID("WScript.Shell") is { } type && Activator.CreateInstance(type) is { } shell
                    && shell.GetType().InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, [lnk], CultureInfo.InvariantCulture) is { } raccourci
                    ? raccourci.GetType().InvokeMember("Arguments", BindingFlags.GetProperty, null, raccourci, null, CultureInfo.InvariantCulture) as String ?? ""
                    : "";
            }
            catch (Exception)
            {
                return "";
            }
        }
    }
}
