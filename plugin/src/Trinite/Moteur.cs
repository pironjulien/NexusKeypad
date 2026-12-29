namespace Loupedeck.TrinitePlugin
{
    using System;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;

    // Ce que voit une touche à un instant donné.
    public sealed class Scene
    {
        public required Instantane Instantane { get; init; }
        public Double Temps { get; init; }
        public required Double[] Appuis { get; init; }
        public Double PhotoCopiee { get; init; }
        public Double CaptureCollee { get; init; }

        // Heure du poste à cet instant (horloge de la touche Photo sans téléphone, Agenda) : figée par scène, une même
        // scène donne les mêmes pixels.
        public DateTime Maintenant { get; init; } = DateTime.Now;

        // Page 2 : état du poste (null tant que la page n'a pas été affichée) ; dernier appui sur la touche des mises à jour.
        public Poste? Poste { get; init; }
        public Double MiseAJour { get; init; } = -99;
        public Double MiseAJourFinie { get; init; } = -99;
        public Boolean MiseAJourReussie { get; init; } = true; // les deux pages lancées ou à jour

        // Site dessiné sur sa touche ; null : le réglage du poste (Signet.Reglage).
        public Signet? Site { get; init; }

        public Boolean Appui(Int32 touche) => this.Temps - this.Appuis[touche] < 0.2;

        // Secondes depuis que le pad a lancé chaque IA (sa tête se réveille pendant le démarrage).
        public Double[] Lancements { get; init; } = [99, 99, 99];
    }

    // Lit l'état chaque seconde (le téléphone toutes les 3 s, et dès qu'il prévient) et redessine les touches animées
    // jusqu'à 12 fois par seconde, en n'envoyant au pad que les images qui ont changé.
    public sealed class Moteur : IDisposable
    {
        public const Int32 Capture = 6;
        public const Int32 Photo = 7;
        public const Int32 Dictee = 8;

        // Page 2 : le poste.
        public const Int32 VolumeMoins = 9;
        public const Int32 Muet = 10;
        public const Int32 VolumePlus = 11;
        public const Int32 Gmail = 12;
        public const Int32 Agenda = 13;
        public const Int32 Messages = 14;
        public const Int32 Sante = 15;
        public const Int32 MisesAJour = 16;
        public const Int32 Site = 17;
        public const Int32 Touches = 18;

        // Touches proposées dans Options+ (« Key 1 » à « Key N ») : à partir de la place Premiere de Disposition. SiteAPart :
        // la touche du site est une commande à part (WebsiteCommand), avec l'adresse choisie par l'utilisateur.
#if MARKETPLACE
        // Édition du Logi Marketplace (Edition=Marketplace) : la Trinité seule, page 1. La page 2 (le poste) n'a pas de
        // lien avec les agents : un plugin du Marketplace ne doit porter que sa fonction principale.
        public const Int32 Premiere = 0;
        public const Int32 Proposees = 9;
        public const Boolean SiteAPart = false;
#elif POSTE
        // Édition PC Dashboard (Edition=Poste), second plugin du Marketplace : la page 2 seule, ses 8 touches, plus le site
        // à part (aucun site par défaut : Logitech refuse la promotion). Ni agents, ni photo du téléphone, ni tube d'essais.
        public const Int32 Premiere = 9;
        public const Int32 Proposees = 8;
        public const Boolean SiteAPart = true;
#elif COMPLETE
        // Édition AI Coding Agents + PC (Edition=Complete), troisième plugin du Marketplace : les deux pages, 17 touches,
        // plus le site à part comme dans PC Dashboard (adresse choisie dans Options+, aucun site par défaut).
        public const Int32 Premiere = 0;
        public const Int32 Proposees = Touches - 1;
        public const Boolean SiteAPart = true;
#else
        // Version complète des sources (GitHub) : le site vient du réglage du poste (Signet, site.json).
        public const Int32 Premiere = 0;
        public const Int32 Proposees = Touches;
        public const Boolean SiteAPart = false;
#endif

        // Touche affichée à chaque place du pad (de gauche à droite, de haut en bas ; page 1 puis page 2) : Claude au
        // milieu, entre Codex à gauche et Antigravity à droite, qu'il fait travailler par le relais ; ses quotas dessous.
        public static readonly Int32[] Disposition = [1, 0, 2, 4, 3, 5, Capture, Photo, Dictee, 9, 10, 11, 12, 13, 14, 15, 16, 17];

        public static Int32 Place(Int32 touche) => Array.IndexOf(Disposition, touche);

        private readonly Observateur _observateur = new();
        private readonly Stopwatch _horloge = Stopwatch.StartNew();
        private readonly Double[] _appuis = Enumerable.Repeat(-9.0, Touches).ToArray();
        private volatile Int32 _page = Premiere < 9 ? 1 : 2; // page que le pad affiche : celle de sa dernière demande d'image
        private Double _demande = -99; // dernière demande d'image du pad (édition PC Dashboard : rien n'est lu sans elle)
        private Poste? _poste;
        private volatile Tuple<Int32, Int32>? _notifications; // mails, messages : objet entier, jamais lu à moitié écrit
        private Double _notificationsLues = -99;
        private Int32 _notificationsEnCours;
        private Double _miseAJour = -99; // dernier appui sur la touche des mises à jour (Windows Update et Store)
        private Double _miseAJourFinie = -99; // fin de ce qu'il a lancé
        private Boolean _miseAJourReussie = true;
        private Task _miseAJourTache = Task.CompletedTask;
        private readonly CancellationTokenSource _arretMiseAJour = new(); // annule une mise à jour en cours à l'arrêt
        private volatile String[] _titres = []; // titres des fenêtres de Chrome (non-lus de Gmail et Messages)
        private Double _titresLus = -99;
        private Int32 _titresEnCours;
        private volatile Tuple<Int32, DateTime>? _gmailNexusBrowser; // non-lus Gmail donnés par NexusBrowser et leur date

        // Pris seulement s'il a moins de 3 min AU MOMENT de s'en servir (une relecture bloquée ne garde pas un vieux nombre).
        private static Int32? NonPerime(Tuple<Int32, DateTime>? compte) =>
            compte is not null && DateTime.UtcNow - compte.Item2 < TimeSpan.FromMinutes(3) ? compte.Item1 : null;

        // ~/.nexus/nexus-browser/compteurs.json, écrit chaque minute par NexusBrowser quand sa case est cochée : une entrée
        // par profil Chrome (« sources »), la somme des comptes de moins de 3 min ; null sinon (NexusBrowser absent, case
        // décochée, Chrome fermé, session Gmail fermée). L'ancien format (un seul « gmail ») est encore lu.
        private static Tuple<Int32, DateTime>? GmailNexusBrowser()
        {
            try
            {
                var fichier = Path.Combine(Environment.GetEnvironmentVariable("USERPROFILE") ?? "", ".nexus", "nexus-browser", "compteurs.json");
                if (!File.Exists(fichier))
                {
                    return null;
                }

                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(fichier));
                var entrees = doc.RootElement.TryGetProperty("sources", out var sources) && sources.ValueKind == System.Text.Json.JsonValueKind.Object
                    ? sources.EnumerateObject().Select(p => p.Value).ToList()
                    : [doc.RootElement];
                // Somme datée par sa source la PLUS ANCIENNE : elle périme quand la première de ses sources périme (datée par
                // la plus récente, un vieux compte restait compté jusqu'à 6 min, relecture de Codex, 25/10).
                Int32? somme = null;
                var plusAncienne = DateTime.MaxValue;
                foreach (var e in entrees)
                {
                    if (!e.TryGetProperty("at", out var at) || !DateTime.TryParse(at.GetString(), System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.AdjustToUniversal, out var quand) || DateTime.UtcNow - quand > TimeSpan.FromMinutes(3))
                    {
                        continue;
                    }

                    if (e.TryGetProperty("gmail", out var g) && g.ValueKind == System.Text.Json.JsonValueKind.Number && g.TryGetInt32(out var n) && n >= 0)
                    {
                        somme = (somme ?? 0) + n;
                        plusAncienne = quand < plusAncienne ? quand : plusAncienne;
                    }
                }

                return somme is Int32 total ? Tuple.Create(total, plusAncienne) : null;
            }
            catch (Exception)
            {
                return null; // en cours d'écriture : relu dans 3 s
            }
        }
        private readonly Action<Int32> _redessiner;
        private readonly Object _envoi = new();
        private readonly BitmapImage[] _images = new BitmapImage[Touches];
        private readonly Byte[][] _pixels = new Byte[Touches][];
        private Timer? _lecture;
        private Timer? _animation;
#if !POSTE
        private Timer? _telephone; // pas de photo du téléphone dans l'édition PC Dashboard
#endif
        private Instantane _instantane = Instantane.Vide;
#if !POSTE
        // Objet entier publié après une lecture normale du moteur. Le pilote ne déclenche aucune nouvelle lecture.
        private volatile Tuple<Instantane, DateTime> _diagnostic = Tuple.Create(Instantane.Vide, DateTime.MinValue);
#endif
#if POSTE
        private readonly Double _photoCopiee = -9; // ni photo ni capture dans l'édition PC Dashboard
        private readonly Double _captureCollee = -9;
#else
        private Double _photoCopiee = -9;
        private Double _captureCollee = -9;
        private Int32 _derniereIa = -1; // dernière IA vue au premier plan : la capture y va quand aucune IA n'est devant
#endif
        private Int64 _tic;
        private Int32 _telephoneOccupe;
        private Int32 _telephoneEncore;
        private Int32 _lectureOccupee;
#if NEXUS || DEBUG
        private readonly GardeLogi _gardeLogi = new(GardeLogi.Defaut, () => DateTime.UtcNow);
        private readonly ReveilPad _reveilPad = new();
#endif
#if !POSTE
        private String _resumeJournal = ""; // dernier résumé écrit au journal (états, tranches de quota)
        private DateTime _codexOuverteLe; // heure (UTC) de la dernière conversation que le pad a ouverte dans Codex
#endif
        private Int32 _animationOccupee;
        private Pilote? _pilote;
        private readonly System.Collections.Concurrent.BlockingCollection<(Double Quand, Int32 Touche, Action Geste, TaskCompletionSource<String> Issue)> _gestes = [];
        private Thread? _filGestes;
        private volatile Boolean _arret;
        private Double _teteRatee = -9; // instant où une tête n'a pas amené son appli devant en 3 s
        private readonly String?[] _ouverte = new String?[3]; // dernière conversation ouverte par chaque tête
        private Int32 _appuiFenetre; // numéro du dernier appui qui amène une fenêtre devant (têtes, page 2)

        public Moteur(Action<Int32> redessiner) => this._redessiner = redessiner;

        // Dernière image envoyée d'une touche (116 px), que le service redemande juste après l'avis de changement.
        public BitmapImage Image(Int32 touche) => this._images[touche];

        // Le pad demande l'image d'une touche (116 px) : sa page est celle qu'il affiche. Le service ne demande que les
        // images des touches affichées, à chaque changement de page et après chaque avis : la page cachée n'est ni relue
        // ni dessinée, et la page affichée l'est, même quand ses images ne changent pas (l'ancienne règle, fondée sur les
        // avis de changement, laissait une page cachée « affichée » tant que son image restait identique, relecture de
        // Codex, 25/10).
        public void Demande(Int32 touche)
        {
            this._page = Place(touche) < 9 ? 1 : 2;
            this._demande = this._horloge.Elapsed.TotalSeconds;
        }

#if !POSTE
        // Relevé forcé du quota d'Antigravity (pilote) : rend ce qui a été lu.
        public String ReleverAntigravity()
        {
            var q = this._observateur.ReleverAntigravity();
            return q is null ? "rien lu (" + (QuotaAntigravity.Derniere == IssueQuota.Lu ? "interface occupée par un geste"
                : QuotaAntigravity.Message(QuotaAntigravity.Derniere)) + ")" : $"5 h {q.Cinq * 100:0} % utilisés, semaine {q.Semaine * 100:0} % utilisés";
        }
#endif

        // Résumé de la dernière lecture (journal et pilote).
        public String Resume { get; private set; } = "";

#if !POSTE
        // Lecture du cache seulement : ni Observateur, ni CDP/UIA, ni vérification de connexion supplémentaire.
        public String Snapshot()
        {
            var diagnostic = this._diagnostic;
            return SnapshotJson(diagnostic.Item1, diagnostic.Item2, DateTime.UtcNow);
        }

        // Forme minimale et versionnée, sans titre, prompt, réponse ni chemin de photo.
        public static String SnapshotJson(Instantane? instantane, DateTime lu, DateTime maintenant)
        {
            instantane ??= Instantane.Vide;
            String? Date(DateTime date) => date == DateTime.MinValue ? null : date.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            Double? Nombre(Double? nombre) => nombre is Double n && Double.IsFinite(n) ? n : null;
            String[] agents = ["claude", "codex", "antigravity"];
            String? Agent(Int32 index) => index is >= 0 and < 3 ? agents[index] : null;
            return System.Text.Json.JsonSerializer.Serialize(new
            {
                schema = 1,
                product = "NexusKeypad",
                version = typeof(Moteur).Assembly.GetName().Version?.ToString(3),
                source = "cached-pad-snapshot",
                generated_at = Date(maintenant),
                sampled_at = Date(lu),
                available = lu != DateTime.MinValue,
                screen_off = instantane.Eteint,
                foreground_agent = Agent(instantane.Devant),
                dictation = new { active = instantane.Dictee, agent = Agent(instantane.DicteeIa) },
                agents = Enumerable.Range(0, agents.Length).Select(i =>
                {
                    var conversations = instantane.Conversations?.ElementAtOrDefault(i) ?? [];
                    var ouverte = instantane.Ouverte?.ElementAtOrDefault(i) == true;
                    var quota = instantane.Quotas?.ElementAtOrDefault(i);
                    var connexion = instantane.Connexions?.ElementAtOrDefault(i);
                    return new
                    {
                        id = agents[i],
                        app_open = ouverte,
                        active_conversations = instantane.Ouvertes?.ElementAtOrDefault(i) ?? 0,
                        state = (!ouverte ? Etat.Ferme : conversations.FirstOrDefault()?.Etat ?? Etat.Repos).ToString(),
                        conversations = conversations.Select(c => new { id = c.Id, state = c.Etat.ToString(),
                            since = Date(c.Depuis), activity_at = Date(c.Activite), seen = c.Vu, relay = c.Relais }).ToArray(),
                        quota = quota is null ? null : new { five_hour_used = Nombre(quota.Cinq), week_used = Nombre(quota.Semaine), selected_group = quota.GroupeSelectionne,
                            groups = quota.Groupes.Select(g => new { five_hour = g.Cinq, used = Nombre(g.Utilise), resets_at = g.Fin is DateTime fin ? Date(fin) : null,
                                group = g.Groupe, principal = g.Principal }).ToArray() },
                        connection = connexion is null ? null : new { state = connexion.Etat.ToString(),
                            pending_reason = connexion.CodeAttente,
                            prepared_at = connexion.PrepareLe is DateTime prepare ? Date(prepare) : null,
                            first_activity_event_observed = connexion.PremierEvenementObserve },
                    };
                }).ToArray(),
            });
        }
#endif

        // Les 9 touches d'une page telles qu'envoyées au pad, en grille 3 × 3 (PNG) : ce que l'utilisateur voit, pour les
        // essais. Page 2 cachée : son poste est relu et ses touches dessinées à neuf (rien d'envoyé au pad).
        public Byte[] Planche(Int32 page = 1)
        {
            if (page == 2)
            {
                this._poste = this.LirePoste();
            }

            const Int32 Ecart = 12;
            using var b = new BitmapBuilder(3 * Rendu.T + 4 * Ecart, 3 * Rendu.T + 4 * Ecart);
            b.Clear(new BitmapColor(200, 198, 192));
            for (var t = 0; t < 9; t++)
            {
                var touche = Disposition[(page - 1) * 9 + t];
                var image = page == 2 ? Rendu.Image(touche, this.Scene()).Image : this._images[touche] ?? Rendu.Image(touche, this.Scene()).Image;
                b.DrawImage(image, Ecart + t % 3 * (Rendu.T + Ecart), Ecart + t / 3 * (Rendu.T + Ecart), Rendu.T, Rendu.T, BitmapRotation.None);
            }

            return b.ToArray(BitmapImageFormat.Png);
        }

        // Dessine la touche et ne prévient le service que si l'image a changé : chaque image envoyée au pad lui coûte
        // bien plus cher que son dessin (beaucoup d'images animées sont identiques d'un tour à l'autre).
        private void Envoyer(Int32 touche)
        {
            lock (this._envoi)
            {
                var pixels = Rendu.Image(touche, this.Scene(), this._pixels[touche], out var image);
                if (image is null)
                {
                    return;
                }

                this._pixels[touche] = pixels;
                this._images[touche] = image;
            }

            Interlocked.Increment(ref this._envois);
            this._redessiner(touche);
        }

        public void Demarrer()
        {
            // Les gestes passent l'un après l'autre, sous le verrou commun aux interfaces ouvertes par les relevés ; un geste
            // en attente depuis plus de 5 s (la file était bloquée) est abandonné plutôt que lancé en retard.
            this._filGestes = new Thread(() =>
            {
                foreach (var (quand, touche, geste, issue) in this._gestes.GetConsumingEnumerable())
                {
                    if (this._arret)
                    {
                        issue.TrySetResult("abandonné : plugin en arrêt");
                        break;
                    }

                    if (this._horloge.Elapsed.TotalSeconds - quand > 5)
                    {
                        this.Abandonner(touche);
                        issue.TrySetResult("abandonné : attente de plus de 5 s");
                        continue;
                    }

                    lock (Interface.Verrou)
                    {
                        // Revalidé sous le verrou : un relevé a pu le tenir pendant l'arrêt du plugin ou plus de 5 s.
                        if (this._arret || this._horloge.Elapsed.TotalSeconds - quand > 5)
                        {
                            this.Abandonner(touche);
                            issue.TrySetResult("abandonné : attente de plus de 5 s");
                            continue;
                        }

                        // Pressé avant qu'une tête n'échoue à mettre son appli devant : il viserait l'appli d'avant.
                        if (quand < this._teteRatee)
                        {
                            PluginLog.Warning("geste abandonné : l'appli demandée juste avant n'est pas venue devant");
                            issue.TrySetResult("abandonné : tête précédente ratée");
                            continue;
                        }

                        try
                        {
                            geste();
                        }
                        finally
                        {
                            issue.TrySetResult("fait"); // refus éventuel du geste : au journal
                        }
                    }
                }
            })
            { IsBackground = true, Name = "gestes du pad" };
            this._filGestes.Start();
            this._pilote = new Pilote(this);
            this._pilote.Demarrer();
#if !POSTE
            Task.Run(() =>
            {
                try
                {
                    var retires = Observateur.PurgerEtats(Observateur.DossierEtats, DateTime.UtcNow);
                    if (retires > 0)
                    {
                        PluginLog.Info($"états des hooks : {retires} fichier(s) de plus de 7 jours retiré(s)");
                    }
                }
                catch (Exception e)
                {
                    PluginLog.Error(e, "purge des états des hooks");
                }
            });
#endif
            Observateur.SuivreEcran();
            this._lecture = new Timer(_ => this.Lire(), null, 0, 1000);
            this._animation = new Timer(_ => this.Animer(), null, 500, AnimationMs);
#if !POSTE
            // Photo du téléphone (page 1) : l'édition PC Dashboard ne lit du téléphone que ses notifications.
            this._telephone = new Timer(_ => this.Telephone(filet: true), null, 1000, 3000);
            this._observateur.Telephone.Veiller(() => Task.Run(this.Telephone));
#endif
        }

        // Une scène neuve à chaque appel (instantané du moment), d'où une méthode et non une propriété. Photo toujours la
        // plus récente (sans attendre la lecture suivante).
        public Scene Scene() => new()
        {
            Instantane = this._instantane with { Photo = this._observateur.Telephone.Derniere },
            Temps = this._horloge.Elapsed.TotalSeconds,
            Appuis = this._appuis,
            PhotoCopiee = this._photoCopiee,
            CaptureCollee = this._captureCollee,
            Poste = this._poste,
            MiseAJour = this._miseAJour,
            MiseAJourFinie = this._miseAJourFinie,
            MiseAJourReussie = this._miseAJourReussie,
            Lancements = [Gestes.LanceIlYA(0), Gestes.LanceIlYA(1), Gestes.LanceIlYA(2)],
        };

        // Un appui : action hors du fil du service (ouvrir une appli ou taper prend du temps).
        // Rend l'issue du geste (« fait », ou la raison de l'abandon), une fois passé dans la file : le pilote l'attend.
        // site : adresse de la touche du site quand elle est une commande à part (WebsiteCommand) ; sinon son réglage.
        public Task<String> Appuyer(Int32 touche, Signet? site = null)
        {
            var scene = this.Scene();
            this._appuis[touche] = scene.Temps;
            this.Envoyer(touche);

            // Une touche qui amène une fenêtre devant prend un numéro dès l'appui : une descente n'est valable que tant
            // qu'aucun appui de ce genre ne l'a suivie. Celle de Claude défile par UI Automation, ce qui le ramenait
            // devant (tête 1 puis tête 3 : Claude revenait 1 à 2 s après, 25/10). Le numéro est pris à l'appui, pas au
            // lancement de la descente : un geste encore en cours ne la revalide plus (relecture de Codex, 25/10).
            var appui = touche < Capture || touche >= Gmail
                ? Interlocked.Increment(ref this._appuiFenetre)
                : Volatile.Read(ref this._appuiFenetre);

            // Les gestes passent l'un après l'autre, dans l'ordre des appuis : deux appuis rapides (tête puis Dictée,
            // Dictée deux fois) ne se chevauchent plus.
            var issue = new TaskCompletionSource<String>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (this._arret || this._gestes.IsAddingCompleted)
            {
                return Task.FromResult(Ignoree(touche));
            }

            if (!this._gestes.TryAdd((scene.Temps, touche, () =>
            {
                // Journal commun (Journal.cs) : IA visée, nom fixe de la touche, issue et cause courte ; rien hors des IA.
                var chrono = Stopwatch.StartNew();
#if !POSTE
                var cible = -1;
                var geste = "?";
#endif
                var reussi = "✓";
                String? cause = null;
                try
                {
#if !POSTE
                    // Le même appui prépare son IA avant toute commande ; un appui de configuration ne peut pas
                    // ouvrir ensuite un ancien chat, ni valider un collage déjà en attente dans la file.
                    if (touche < Capture && ConnexionPad.Traiter(touche % 3))
                    {
                        (cible, geste) = (touche % 3, "connect");
                        this._teteRatee = this._horloge.Elapsed.TotalSeconds;
                        return;
                    }
#endif
                    switch (touche)
                    {
#if !POSTE
                        case Capture:
                            // L'écran tel que l'utilisateur le voit (capturé avant de changer d'appli).
                            geste = "capture";
                            (cible, cause) = this.CollerDansIa("Capture", () => Ecran.Capturer() is { } capture
                                && this._observateur.Telephone.Publier(capture, "Capture"),
                                () => this._captureCollee = this._horloge.Elapsed.TotalSeconds);
                            break;
                        case Photo when this._observateur.Telephone.Derniere is null:
                            // Sans téléphone, la touche est une horloge : notifications et calendrier de Windows (Win+N) ;
                            // un deuxième appui les referme.
                            Gestes.CentreDeNotifications();
                            break;
                        case Photo:
                            geste = "photo";
                            (cible, cause) = this.CollerDansIa("Photo", this._observateur.Telephone.Copier, () => this._photoCopiee = this._horloge.Elapsed.TotalSeconds);
                            break;
                        case Dictee:
                            geste = "dictate";
                            var dictee = Gestes.Dicter();
                            if (dictee >= 0 && dictee < 3)
                            {
                                cible = dictee;
                                this._observateur.SuivreDictee(dictee); // touche rouge seulement pour une dictée lancée, dans son appli
                                if (dictee == 1)
                                {
                                    // La touche est partie ; Codex ne montre pas si son micro s'est ouvert.
                                    (reussi, cause) = ("~", "dictation key sent, Codex does not show its state");
                                }
                            }
                            else if (dictee == Gestes.DicteeArretee)
                            {
                                cible = this._instantane.DicteeIa;
                            }
                            else if (dictee < 0)
                            {
                                // Geste refusé ou effet illisible : aucune preuve d'effet à annoncer.
                                (reussi, cause) = ("~", "dictation effect not verified");
                            }

                            break;
                        case < 3:
                            // Ligne du haut : la conversation qui clignote, sinon l'appli de l'IA ; appli déjà devant, la
                            // conversation suivante (urgentes d'abord, puis de la plus récente à la plus ancienne).
                            cible = touche;
                            var c = this.Cible(touche, scene.Instantane);
                            geste = c is not null ? "open_conversation" : "open_app";
                            if (c is not null)
                            {
                                // Vue seulement si elle s'est vraiment ouverte ; sinon l'alerte reste, et les gestes déjà
                                // pressés (Photo, Capture) ne partent pas dans la conversation d'avant.
                                if (!Gestes.Ouvrir(touche, c))
                                {
                                    this._teteRatee = this._horloge.Elapsed.TotalSeconds;
                                    (reussi, cause) = ("✗", "not opened");
                                    PluginLog.Warning($"tête {touche + 1} : la conversation ne s'est pas ouverte"); // jamais son titre
                                }
                                else if (this.Devant(touche))
                                {
                                    this._observateur.MarquerVu(c.Agent, c.Id); // ouverte et devant : vue
                                    this._ouverte[touche] = c.Id;
                                    if (touche == 1) { this._codexOuverteLe = DateTime.UtcNow; }
                                    this.Descendre(touche, appui);
                                }
                                else
                                {
                                    (reussi, cause) = ("~", "not in front");
                                }
                            }
                            else
                            {
                                Gestes.Premier(touche);
                                if (this.Devant(touche))
                                {
                                    this.Descendre(touche, appui); // appli ramenée devant : sa conversation aussi, jusqu'au bout
                                }
                                else
                                {
                                    (reussi, cause) = ("~", "not in front");
                                }
                            }

                            break;
#endif
                        case >= VolumeMoins:
                            this.Page2(touche, site);
                            break;
#if !POSTE
                        default:
                            // Ligne des jauges : le détail des quotas de l'IA ; appli pas encore prête, elle est seulement
                            // lancée ou ramenée (un appui rejoué plus tard pouvait reprendre le premier plan après un geste
                            // plus récent) : l'appui suivant ouvre le détail.
                            (cible, geste) = (touche % 3, "usage");
                            if (!Gestes.Utilisation(touche % 3))
                            {
                                (reussi, cause) = ("~", "app not ready");
                                PluginLog.Info($"Utilisation : appli de la touche {touche + 1} pas encore prête, seulement lancée");
                            }

                            break;
#endif
                    }
                }
                catch (Exception e)
                {
                    (reussi, cause) = ("✗", Cause(e));
                    PluginLog.Error(e, $"touche {touche + 1}");
                    if (touche < Capture)
                    {
                        this._teteRatee = this._horloge.Elapsed.TotalSeconds; // tête en échec : la suite viserait l'appli d'avant
                    }
                }
                finally
                {
#if !POSTE
                    Terminer(touche, cible, geste, reussi, cause, chrono.Elapsed.TotalMilliseconds);
#endif
                    issue.TrySetResult(ResultatGeste(reussi, cause));
                }
            }, issue)))
            {
                return Task.FromResult(Ignoree(touche));
            }

            return issue.Task;
        }

        // Appui refusé pendant l'arrêt du plugin : au journal du pad, et au journal commun quand l'IA visée se déduit de la
        // seule touche (ligne des têtes, ligne des jauges) ; les autres attendent le geste pour connaître la leur.
        internal static String Ignoree(Int32 touche)
        {
            PluginLog.Warning($"touche {touche + 1} ignorée : plugin en cours d'arrêt");
#if NEXUS
            if (touche < Capture)
            {
                Journaliser(touche % 3, touche < 3 ? "head" : "usage", "✗", "plugin stopping", 0);
            }
#endif
            return "ignoré : plugin en arrêt";
        }

        // Cause d'une exception pour le journal commun et la réponse du pilote : son type, puis le début de son message,
        // coupé au premier guillemet, deux-points, parenthèse, crochet, barre ou retour à la ligne (la suite peut être un
        // chemin ou un texte de l'écran), 80 caractères au plus (FORMAT.md, champ erreur).
        internal static String Cause(Exception e)
        {
            var message = e.Message;
            var fin = message.IndexOfAny(['"', '\'', ':', '(', '[', '{', '\\', '/', '\r', '\n']);
            message = (fin < 0 ? message : message[..fin]).Trim();
            var cause = message.Length > 0 ? e.GetType().Name + " - " + message : e.GetType().Name;
            return cause.Length > 80 ? cause[..80].TrimEnd() : cause;
        }

#if !POSTE
        // Fin d'un appui : un abandon sans IA visée (dictée refusée, copie ratée avant toute IA) n'a pas de place au journal
        // commun, rangé par IA : il va au journal du pad (une exception y est déjà, par PluginLog.Error).
        internal static void Terminer(Int32 touche, Int32 cible, String geste, String reussi, String? cause, Double ms)
        {
            if (cible < 0 && cause is not null && reussi != "✗")
            {
                PluginLog.Warning($"touche {touche + 1} ({geste}) sans IA visée : {ResultatGeste(reussi, cause)}");
            }
#if NEXUS
            Journaliser(cible, geste, reussi, cause, ms);
#endif
        }
#endif

#if NEXUS
        // Ligne du journal commun pour un geste fini (Journal.cs), appelée par chaque appui ; testée telle quelle (les
        // gestes eux-mêmes touchent de vraies fenêtres). Sans cause : réussi ; cause d'un abandon sans échec explicite
        // (copie, collage) : échec.
        internal static void Journaliser(Int32 cible, String geste, String reussi, String? cause, Double ms) =>
            Journal.Ecrire(cible, geste, cause is null ? "✓" : reussi == "✓" ? "✗" : reussi, ms, cause);
#endif

        // Réponse du pilote : un refus ou un résultat inconnu ne peut jamais être annoncé comme « fait ».
        public static String ResultatGeste(String issue, String? cause) => cause is null && issue == "✓" ? "fait"
            : issue == "~" ? "inconnu : " + (cause ?? "effect not verified")
            : "échec : " + (cause ?? "effect not verified");

        // Une lecture à la fois : une lecture lente (page Models d'Antigravity, port muet) ne doit ni se doubler ni écraser une plus récente.
        private void Lire()
        {
            if (this._arret || Interlocked.Exchange(ref this._lectureOccupee, 1) == 1)
            {
                return;
            }

            try
            {
                var avant = this._instantane;
#if POSTE
                // Édition PC Dashboard : ni agents ni quotas à lire, seulement l'écran éteint.
                this._instantane = avant with { Eteint = this._observateur.Eteint };
#else
                this._instantane = this._observateur.Lire();
                this._diagnostic = Tuple.Create(this._instantane, DateTime.UtcNow);
                if (this._instantane.Devant >= 0)
                {
                    this._derniereIa = this._instantane.Devant;
                }

                var resume = String.Join(" | ", Enumerable.Range(0, 3).Select(i =>
                    $"{Observateur.Agents[i]} {this._instantane.Ouvertes[i]} conv. : {(!this._instantane.Ouverte[i] ? "Fermé" : this._instantane.Premiere(i)?.Etat.ToString() ?? "—")}{(this._instantane.Alerte(i) is not null ? "·alerte" : "")}" +
                    $" ; quota 5 h {this._instantane.Quotas[i]?.Cinq * 100:0} % semaine {this._instantane.Quotas[i]?.Semaine * 100:0} %"));
                this.Resume = resume;
                var journal = ResumeJournal(this._instantane);
                if (journal != this._resumeJournal)
                {
                    this._resumeJournal = journal;
                    PluginLog.Info($"conversations : {journal}");
                }
#endif
#if NEXUS || DEBUG
                // Vu s'éteindre par Windows après l'avoir vu allumé (GardeLogi). Édition NexusKeypad seulement : les éditions
                // du Marketplace ne relancent pas le service de l'utilisateur.
                var garder = this._gardeLogi.Relancer(this._observateur.EcranConnu, this._instantane.Eteint);
#endif
                if (avant.Eteint != this._instantane.Eteint)
                {
                    PluginLog.Info(this._instantane.Eteint ? "écran éteint : ciel de nuit" : "écran rallumé : le pad est redessiné");
#if NEXUS || DEBUG
                    if (this._instantane.Eteint)
                    {
                        this._reveilPad.Eteindre();
                    }
                    else
                    {
                        this._reveilPad.Reveiller(this._horloge.Elapsed.TotalSeconds);
                    }
#endif
                    this.Tout();
                }

#if NEXUS || DEBUG
                if (garder)
                {
                    GarderAllume();
                }
                else if (this._reveilPad.Muet(this._horloge.Elapsed.TotalSeconds, Volatile.Read(ref this._demande)))
                {
                    PluginLog.Warning($"écran rallumé : le pad n'a demandé aucune image en {ReveilPad.Delai:0} s, service Logi relancé");
                    this._gardeLogi.Noter();
                    GarderAllume(reveil: true);
                }
#endif
            }
            catch (Exception e)
            {
                PluginLog.Error(e, "lecture de l'état");
            }
            finally
            {
                Volatile.Write(ref this._lectureOccupee, 0);
            }
        }

#if !POSTE
        // Ligne « conversations » du journal : les changements utiles seulement, appli ouverte ou fermée, ce qui appelle
        // l'utilisateur (attente, fin, autorisation, erreur, limite, alerte) et les quotas par tranche (< 50 %, ≥ 50, ≥ 80,
        // ≥ 95 %, plein). Écrite à chaque point de quota, elle faisait les trois quarts du journal (27/11) ; puis à chaque
        // passage entre repos, travail et fond, et à chaque conversation ouverte ou fermée : 950 lignes en 7 jours (13/12).
        // Ces trois états sont notés « ouvert » ; le détail reste dans Resume (pilote) et le journal des hooks.
        internal static String ResumeJournal(Instantane instantane) => String.Join(" | ", Enumerable.Range(0, 3).Select(i =>
            $"{Observateur.Agents[i]} : {EtatJournal(instantane, i)}{(instantane.Alerte(i) is not null ? "·alerte" : "")}" +
            $" ; quota 5 h {Tranche(instantane.Quotas[i]?.Cinq)} semaine {Tranche(instantane.Quotas[i]?.Semaine)}"));

        private static String EtatJournal(Instantane instantane, Int32 i) => !instantane.Ouverte[i] ? "Fermé"
            : instantane.Premiere(i)?.Etat switch
            {
                null => "—",
                Etat.Repos or Etat.Travaille or Etat.EnFond => "ouvert",
                Etat etat => etat.ToString(),
            };

        private static String Tranche(Double? part) => part switch
        {
            null => "—",
            >= 0.995 => "plein",
            >= 0.95 => "≥ 95 %",
            >= 0.8 => "≥ 80 %",
            >= 0.5 => "≥ 50 %",
            _ => "< 50 %",
        };
#endif

#if NEXUS || DEBUG
        // Logi endort le pad quand l'écran s'éteint (ordre GoToSleep de l'agent Options+), sans réglage pour l'en empêcher ;
        // un service de plugins relancé après ne le reçoit pas et rallume le pad, sans rallumer l'écran (vu le 28/10 et le
        // 02/11). Son réveil direct (WakeUp) rallume l'écran, lui. Le service est donc relancé par son outil officiel,
        // 3 s après l'extinction (l'ordre est passé), au plus une fois par minute (GardeLogi) ; l'agent clavier/souris n'est
        // pas touché. La relance, son contrôle pendant une minute et son journal sont faits par l'exécutable natif du paquet
        // (nexuskeypad-hook logi-garder-allume, hook\GarderAllume.cs, une seule à la fois), créé directement par WMI : enfant
        // du service, il mourrait avec lui. La même relance sert au réveil d'un pad resté muet (ReveilPad).
        private static void GarderAllume(Boolean reveil = false)
        {
            var quand = reveil ? "écran rallumé" : "écran éteint";
            try
            {
                if (EtatsEnDirect.ExePaquet is not { } exe || !File.Exists(exe))
                {
                    PluginLog.Warning($"{quand} : exécutable du paquet introuvable, pad laissé à Logi");
                    return;
                }

                var console = Path.Combine(Environment.SystemDirectory, "conhost.exe");
                var ligne = $"\"{console}\" --headless \"{exe}\" logi-garder-allume \"{JournalDurable.Fichier}\"";
                var code = CreerParWmi(ligne, Path.GetDirectoryName(exe)!);
                if (code != 0)
                {
                    PluginLog.Warning($"{quand} : relance du service Logi refusée par WMI (code {code}), pad laissé à Logi");
                    return;
                }

                if (!reveil)
                {
                    PluginLog.Info("écran éteint : service Logi relancé pour garder le pad allumé");
                }
            }
            catch (Exception e)
            {
                PluginLog.Error(e, "pad gardé allumé");
            }

            // Win32_Process.Create par l'automatisation COM de WMI (WbemScripting), sans PowerShell ni paquet de plus : le
            // processus créé a WmiPrvSE pour parent, hors de l'objet tâche du service.
            static Int32 CreerParWmi(String ligne, String dossier)
            {
                dynamic localisateur = Activator.CreateInstance(Type.GetTypeFromProgID("WbemScripting.SWbemLocator", throwOnError: true)!)!;
                dynamic wmi = localisateur.ConnectServer(".", @"root\cimv2");
                dynamic classe = wmi.Get("Win32_Process");
                dynamic entree = classe.Methods_.Item("Create").InParameters.SpawnInstance_();
                entree.CommandLine = ligne;
                entree.CurrentDirectory = dossier;
                dynamic sortie = classe.ExecMethod_("Create", entree);
                return (Int32)sortie.ReturnValue;
            }
        }
#endif

        // Une lecture à la fois : le rapatriement d'une photo par le Wi-Fi peut dépasser les 3 s entre deux tours. Une
        // demande arrivée pendant une lecture (le téléphone vient d'écrire une image) en relance une juste après.
        private void Telephone() => this.Telephone(filet: false);

        // filet : le tour de 3 s, sauté tant que le téléphone prévient lui-même (Telephone.FiletDu).
        private void Telephone(Boolean filet)
        {
            if (this._arret || (filet && !this._observateur.Telephone.FiletDu()))
            {
                return;
            }

            Volatile.Write(ref this._telephoneEncore, 1);
            // Après avoir rendu la main, une demande arrivée juste avant est reprise : sinon elle attendait le tour suivant.
            while (Volatile.Read(ref this._telephoneEncore) == 1 && Interlocked.Exchange(ref this._telephoneOccupe, 1) == 0)
            {
                try
                {
                    while (Interlocked.Exchange(ref this._telephoneEncore, 0) == 1)
                    {
                        var avant = this._observateur.Telephone.Derniere;
                        this._observateur.Telephone.Rafraichir();
                        if (!ReferenceEquals(avant, this._observateur.Telephone.Derniere))
                        {
                            this.Envoyer(Photo);
                        }
                    }
                }
                catch (Exception e)
                {
                    PluginLog.Error(e, "photo du téléphone");
                }
                finally
                {
                    Volatile.Write(ref this._telephoneOccupe, 0);
                }
            }
        }

        // Têtes des IA qui travaillent ou appellent l'utilisateur : 12 images par seconde, à chaque tour (même cadence que
        // NexusWpp) ; tout le reste un tour sur trois, 4 images par seconde. Chaque image envoyée est dessinée, encodée et
        // poussée au pad par le service Logi, qui en paie l'essentiel : banc du 06/11/2026 (service, extension et agent
        // Options+, en % d'un cœur) à 4 i/s partout ~58 %, 8 i/s partout ~97 %, saturation vers 20 i/s (~65 images/s,
        // 157 %) ; GPU jamais utilisé. Une tête au repos ne change pas d'image : la cadence ne lui coûte rien ; une tête
        // active à 12 au lieu de 8 coûte ~10 points d'un cœur. Les animations suivent le temps réel (Scene.Temps), pas le
        // nombre de tours : leur vitesse ne change pas avec la cadence.
        internal const Int32 AnimationMs = 83;
        private const Int32 ToursLents = 3; // un tour sur trois : 4 images par seconde
        private Int32 _animationMs = AnimationMs;
        private Int32 ToursParSeconde => Math.Max(1, 1000 / Volatile.Read(ref this._animationMs));
        private Int64 _envois;

        // Banc (outils\pad.ps1 cadence <i/s>) : change la cadence du plugin en marche, sans relancer le service Logi ; le
        // plugin relancé repart à la cadence livrée. Renvoie la cadence et les images envoyées au service depuis le départ.
        internal String Cadence(Int32 imagesParSeconde)
        {
            if (imagesParSeconde > 0)
            {
                Volatile.Write(ref this._animationMs, Math.Max(1, 1000 / imagesParSeconde));
                this._animation?.Change(0, Volatile.Read(ref this._animationMs));
            }

            return $"cadence {1000.0 / Volatile.Read(ref this._animationMs):0.#} i/s, {Interlocked.Read(ref this._envois)} images envoyées";
        }

        private void Animer()
        {
            if (this._arret || Interlocked.Exchange(ref this._animationOccupee, 1) == 1)
            {
                return; // le tour précédent dessine encore : celui-ci est sauté
            }

            try
            {
                this._tic++;
                // Écran éteint, pad gardé allumé : ciel de nuit sur la page affichée, les IA 4 fois par seconde, le ciel 2 fois
                // (scintillement lent, peu d'images au pad).
                if (this._instantane.Eteint)
                {
                    if (this._tic % ToursLents == 0)
                    {
                        var page2 = this._page == 2;
                        for (var t = page2 ? VolumeMoins : 0; t < (page2 ? Touches : 9); t++)
                        {
                            if (t < 3 || this._tic % (2 * ToursLents) == 0)
                            {
                                this.Envoyer(t);
                            }
                        }
                    }

                    return;
                }

                // Seule la page affichée est relue et dessinée. Page 1 : têtes qui travaillent ou appellent l'utilisateur 12 fois
                // par seconde, le reste 4 fois (sauf la photo ; sans téléphone, la touche est une horloge animée). Page 2 :
                // relue et dessinée 4 fois par seconde. Seules les images qui ont changé partent au pad.
                if (this._page == 2)
                {
                    // Édition PC Dashboard : ses touches peuvent n'être sur aucune page affichée du pad, et le service ne dit
                    // pas quelle page il montre. Une touche affichée dont l'image ne change pas (Son coupé, volume stable,
                    // silence) n'est plus redemandée : l'absence de demande ne prouve pas que la page est cachée (relecture
                    // de Codex, 25/10). Sans demande depuis 3 s, seul un relevé léger continue, une fois par seconde (son,
                    // processeur, mémoire ; ni Chrome ni le téléphone) : une image qui change part au service, qui la
                    // redemande si sa page est affichée, et tout reprend.
                    var sansDemande = Premiere >= 9 && this._horloge.Elapsed.TotalSeconds - this._demande > 3;
                    if (this._tic % ToursLents != 0 || (sansDemande && this._tic % this.ToursParSeconde != 0))
                    {
                        return;
                    }

                    if (sansDemande)
                    {
                        this._poste = Releve.Lire() with { Mails = this._poste?.Mails, Messages = this._poste?.Messages };
                    }
                    else
                    {
                        this.LireNotifications();
                        this._poste = this.LirePoste();
                    }

                    for (var t = VolumeMoins; t < Touches; t++)
                    {
                        this.Envoyer(t);
                    }

                    return;
                }

                var i = this._instantane;
                var horloge = this._observateur.Telephone.Derniere is null;
                for (var t = 0; t < 9; t++)
                {
#if POSTE
                    var vive = false; // aucune IA sur PC Dashboard
#else
                    var vive = t < 3 && (i.EtatIA(t) is not (Etat.Repos or Etat.Ferme or Etat.Fini) || i.Alerte(t) is not null
                        || i.LiaisonsRelais().Count > 0 || i.DicteeIa == t || Gestes.LanceIlYA(t) < 15);
#endif
                    if ((t != Photo || horloge) && (vive || this._tic % ToursLents == 0))
                    {
                        this.Envoyer(t);
                    }
                }

                // La photo ne bouge pas : redessinée chaque seconde, ou juste après un appui (coche).
                var temps = this._horloge.Elapsed.TotalSeconds;
                if (this._tic % this.ToursParSeconde == 0 || temps - this._photoCopiee < 2 || temps - this._appuis[Photo] < 0.4)
                {
                    this.Envoyer(Photo);
                }
            }
            catch (Exception e)
            {
                PluginLog.Error(e, "animation");
            }
            finally
            {
                Volatile.Write(ref this._animationOccupee, 0);
            }
        }

        // Écran rallumé : les 9 touches de la première page proposée redessinées.
        private void Tout()
        {
            for (var t = 0; t < 9; t++)
            {
                this.Envoyer(Disposition[Premiere + t]);
            }
        }

        // Geste abandonné (file bloquée plus de 5 s). Une tête abandonnée invalide aussi les gestes pressés après elle.
        private void Abandonner(Int32 touche)
        {
            PluginLog.Warning($"touche {touche + 1} abandonnée : elle attendait depuis plus de 5 s");
            if (touche < Capture)
            {
                this._teteRatee = this._horloge.Elapsed.TotalSeconds;
            }
        }

#if !POSTE
        // Conversation qu'ouvre une tête : celle qui clignote, si elle n'est pas déjà affichée ; appli devant, la suivante
        // de la liste (chats du relais compris : ils ne clignotent pas, mais l'utilisateur peut les lire), en boucle. Null : l'appli
        // seule (fermée, derrière sans alerte, ou une seule conversation, déjà affichée).
        // Claude n'est reconnue qu'à son titre : deux du même titre, c'est celle que le pad vient d'ouvrir (sinon le tour
        // restait bloqué sur la seconde, prise pour la première).
        private Conversation? Cible(Int32 agent, Instantane instantane)
        {
            var liste = instantane.Conversations[agent];
            var devant = Observateur.PremierPlan() == Observateur.Processus[agent];
            // Codex ne dit pas quelle conversation il affiche : celle que le pad y a ouverte en dernier en tient lieu.
            var affichee = devant ? this._observateur.ConversationAffichee(agent) ?? (agent == 1 ? this._ouverte[1] : null) : null;
            Boolean Montree(Conversation x) => (agent == 0 ? x.Titre : x.Id) == affichee;
            var ici = Array.FindIndex(liste, x => Montree(x) && x.Id == this._ouverte[agent]);
            ici = ici >= 0 ? ici : Array.FindIndex(liste, Montree);
            PluginLog.Info($"tête {agent + 1} : {liste.Length} conversation(s), devant={devant}, affichée={AfficheeAuJournal(agent, affichee)} (rang {ici})");
            return Choisir(liste, devant, ici, agent == 1 ? this._codexOuverteLe : null);
        }

        // ici : rang de la conversation affichée, -1 si inconnue. supposeeDepuis : pour Codex, ce rang n'est que la dernière
        // ouverture du pad, à cette heure ; l'utilisateur a pu changer de conversation dans Codex. Une alerte née après
        // s'ouvre donc quand même ; plus ancienne, elle est tenue pour affichée, sinon une autorisation bloquerait le tour.
        internal static Conversation? Choisir(Conversation[] liste, Boolean devant, Int32 ici, DateTime? supposeeDepuis)
        {
            if (liste.FirstOrDefault() is { Alerte: true } alerte && (ici < 0 || liste[ici] != alerte || alerte.Depuis > supposeeDepuis))
            {
                return alerte;
            }

            if (!devant || liste.Length == 0 || (liste.Length == 1 && ici == 0))
            {
                return null;
            }

            return liste[(ici + 1) % liste.Length];
        }

        // Conversation affichée, pour le journal : Claude n'est reconnue qu'à son titre, qui n'y est jamais écrit (la ligne
        // 506 le disait, celle-ci l'écrivait à chaque appui d'une tête) ; les deux autres, à leur identifiant.
        internal static String AfficheeAuJournal(Int32 agent, String? affichee) => affichee is null ? "?" : agent == 0 ? "lue" : affichee;

        // Descente hors de la file des gestes : elle ne prend ni le focus ni le clavier (défilement UI Automation ou du
        // DOM), et ses ~4 s (changement de vue de Claude, trois passes) faisaient abandonner les gestes pressés derrière.
        // Caduque dès qu'une touche pressée après son appui amène une autre fenêtre, ou que le plugin s'arrête.
        private void Descendre(Int32 agent, Int32 appui)
        {
            Task.Run(() =>
            {
                try
                {
                    Gestes.Descendre(agent, () => !this._arret && Volatile.Read(ref this._appuiFenetre) == appui);
                }
                catch (Exception e)
                {
                    PluginLog.Error(e, $"descente de la conversation, tête {agent + 1}");
                }
            });
        }

        // Capture ou photo : l'image copiée puis collée (sans envoyer) dans la conversation affichée de l'IA devant, sinon de
        // la dernière IA que l'utilisateur a utilisée, ramenée devant (la photo exigeait une IA devant : depuis une autre appli,
        // l'appui ne faisait rien, 24/10).
        // Sans IA à viser (aucune utilisée depuis le démarrage, ou NexusKeypad coupé pour elle), l'image reste dans le
        // presse-papiers, coche verte comprise, comme Win+Maj+S : la touche ne faisait rien sur un PC sans IA ouverte,
        // et le testeur de Logitech l'a vue « en échec » (18/11/2026).
        // Rend l'IA visée (-1 : aucune) et la cause d'un abandon (null : collée ou copiée), pour le journal commun.
        private (Int32 Cible, String? Cause) CollerDansIa(String geste, Func<Boolean> copier, Action collee)
        {
            var devant = Array.IndexOf(Observateur.Processus, Observateur.PremierPlan());
            var cible = devant >= 0 ? devant : this._derniereIa;
            var coller = cible >= 0 && Connecteurs.EvenementsActifs(Observateur.Agents[cible]);

            var chrono = System.Diagnostics.Stopwatch.StartNew();
            if (!copier() || this._arret)
            {
                return (cible, this._arret ? "stopped" : "copy failed");
            }

            PluginLog.Info($"{geste} : image dans le presse-papiers en {chrono.ElapsedMilliseconds} ms");
            if (!coller)
            {
                PluginLog.Info($"{geste} : {(cible < 0 ? "aucune IA utilisée depuis le démarrage" : "NexusKeypad coupé pour cette IA")}, image laissée dans le presse-papiers");
                collee();
                return (-1, null); // aucune IA visée : rien au journal d'une IA coupée
            }
            if (devant < 0)
            {
                chrono.Restart();
                Gestes.Premier(cible);
                var ramenee = this.Devant(cible);
                PluginLog.Info($"{geste} : IA ramenée devant en {chrono.ElapsedMilliseconds} ms");
                if (!ramenee)
                {
                    return (cible, "not in front");
                }
            }

            // Collé seulement dans l'IA visée au moment de l'appui : si l'utilisateur est passé sur une autre appli pendant
            // la copie, rien n'est collé (relecture de Codex, 25/10).
            if (!Gestes.Coller(geste, cible, this._observateur.Telephone.EncoreCopiee))
            {
                return (cible, "paste failed");
            }

            collee();
            return (cible, null);
        }
#endif

        // Page 2 : gestes immédiats sur le poste.
        private void Page2(Int32 touche, Signet? site)
        {
            switch (touche)
            {
                case VolumeMoins: Releve.Media(Releve.VolumeMoins); break;
                case Muet: Releve.Basculer(0); break;
                case VolumePlus: Releve.Media(Releve.VolumePlus); break;
                case Gmail: AppliWeb.Gmail.Ouvrir(); break;
                case Agenda: AppliWeb.Agenda.Ouvrir(); break;
                case Messages: AppliWeb.Messages.Ouvrir(); break;
                case Sante: Gestes.GestionnaireDesTaches(); break;
                case MisesAJour:
                    // Tout mettre à jour, hors de la file des gestes (jusqu'à 2 min et demie pour Windows Update) et sans rien
                    // amener au premier plan ; la touche s'anime jusqu'à la fin. Un appui pendant ce temps ne relance rien.
                    if (this._miseAJourFinie >= this._miseAJour)
                    {
                        this._miseAJour = this._horloge.Elapsed.TotalSeconds;
                        this._miseAJourTache = Task.Run(() =>
                        {
                            var (store, windows) = Releve.MettreAJour(this._arretMiseAJour.Token);
                            this._miseAJourReussie = store is Releve.IssueMiseAJour.Lancee or Releve.IssueMiseAJour.AJour
                                && windows is Releve.IssueMiseAJour.Lancee or Releve.IssueMiseAJour.AJour;
                            this._miseAJourFinie = this._horloge.Elapsed.TotalSeconds;
                        });
                    }

                    break;
                default: AppliWeb.Site(site ?? Signet.Reglage)?.Ouvrir(); break;
            }

            this._poste = this.LirePoste();
            this.Envoyer(touche);
        }

        // Poste et non-lus de Gmail et Messages : le titre de leur fenêtre ou de leur ONGLET de Chrome sur le PC fait foi
        // (vrais non-lus ; Gmail ouvert dans un onglet n'avait pas de pastille, 25/10), sinon les notifications du
        // téléphone (Messages), sinon pas de pastille. Titres relus toutes les 3 s au plus, hors du fil d'animation (la
        // barre d'onglets de Chrome se lit par UI Automation).
        private Poste LirePoste()
        {
            var maintenant = this._horloge.Elapsed.TotalSeconds;
            if (maintenant - this._titresLus >= 3 && Interlocked.Exchange(ref this._titresEnCours, 1) == 0)
            {
                this._titresLus = maintenant;
                Task.Run(() =>
                {
                    try
                    {
                        // NexusBrowser d'abord, indépendamment de Chrome ; la barre d'onglets (UI Automation, coûteuse pour
                        // Chrome) n'est lue que si elle sert : Gmail sans NexusBrowser, ou Messages sans téléphone.
                        this._gmailNexusBrowser = GmailNexusBrowser();
                        var fenetres = Uia.Fenetres("chrome").Select(Uia.Titre);
                        var onglets = this._gmailNexusBrowser is null || this._notifications is null;
                        this._titres = (onglets ? fenetres.Concat(Uia.OngletsChrome()) : fenetres).ToArray();
                    }
                    catch (Exception e)
                    {
                        PluginLog.Error(e, "titres de Chrome");
                    }
                    finally
                    {
                        Volatile.Write(ref this._titresEnCours, 0);
                    }
                });
            }

            var titres = this._titres;
            return Releve.Lire() with
            {
                // Gmail : sa fenêtre ou son onglet sur le PC, sinon NexusBrowser (case « Mails non lus de Gmail pour le pad »
                // cochée : même Gmail fermé) ; jamais le téléphone, dont les notifications restent après une lecture sur le
                // PC (2 en attente, boîte vide, 25/10).
                Mails = AppliWeb.Gmail.NonLus(titres) ?? NonPerime(this._gmailNexusBrowser),
                Messages = AppliWeb.Messages.NonLus(titres) ?? this._notifications?.Item2,
            };
        }

        // Notifications du téléphone (mails, messages) : relues au plus toutes les 60 s, page 2 affichée, hors du fil
        // d'animation (adb par Wi-Fi peut prendre quelques secondes).
        private void LireNotifications()
        {
            var maintenant = this._horloge.Elapsed.TotalSeconds;
            if (maintenant - this._notificationsLues < 60 || Interlocked.Exchange(ref this._notificationsEnCours, 1) == 1)
            {
                return;
            }

            this._notificationsLues = maintenant;
            Task.Run(() =>
            {
                try
                {
                    this._notifications = this._observateur.Telephone.Notifications() is var (mails, messages) ? Tuple.Create(mails, messages) : null;
                }
                catch (Exception e)
                {
                    PluginLog.Error(e, "notifications du téléphone");
                }
                finally
                {
                    Volatile.Write(ref this._notificationsEnCours, 0);
                }
            });
        }

#if !POSTE
        // Après une tête : son appli doit être devant avant le geste suivant ; sinon les gestes déjà pressés sont abandonnés.
        private Boolean Devant(Int32 agent)
        {
            if (Gestes.AttendreDevant(agent))
            {
                return true;
            }

            this._teteRatee = this._horloge.Elapsed.TotalSeconds;
            PluginLog.Warning($"tête {agent + 1} : l'appli n'est pas venue devant en 3 s");
            return false;
        }
#endif

        public void Dispose()
        {
            // Plus aucun geste après l'arrêt : ceux en file sont abandonnés, celui en cours a 2 s pour finir.
            this._arret = true;
            this._arretMiseAJour.Cancel(); // une mise à jour en cours s'interrompt avant sa prochaine action (5 s au plus)
            try
            {
                this._miseAJourTache.Wait(5000);
            }
            catch (AggregateException e)
            {
                PluginLog.Error(e, "mises à jour à l'arrêt"); // jamais d'exception sur le fil de déchargement du service
            }
            this._gestes.CompleteAdding();
            this._filGestes?.Join(2000);
            this._pilote?.Dispose();
#if POSTE
            foreach (var minuteur in new[] { this._lecture, this._animation })
#else
            foreach (var minuteur in new[] { this._lecture, this._animation, this._telephone })
#endif
            {
                // Attend le tour en cours (une lecture peut ouvrir la page Models d'Antigravity) : 5 s au plus. L'événement
                // n'est détruit que signalé : détruit avant, le minuteur le signalerait ensuite et ferait tomber le service.
                var fini = new ManualResetEvent(false);
                if (minuteur is not null && minuteur.Dispose(fini) && fini.WaitOne(5000))
                {
                    fini.Dispose();
                }
            }

#if !POSTE
            this._observateur.GarderVues(arret: true); // plus aucun tour ni geste n'en note
#endif
            _ = Observateur.ArreterEcran();
            this._observateur.Telephone.Dispose();
        }
    }
}
