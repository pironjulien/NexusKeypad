namespace Loupedeck.TrinitePlugin
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Text.Json;

    // Dernière photo du téléphone par adb (USB ou Wi-Fi jumelé, comme nexus-android) : miniature sur la touche,
    // copie dans le presse-papiers (image + fichier) pour un Ctrl+V dans Claude, Codex ou Antigravity. Sans téléphone
    // (pas d'adb, aucun appareil) : pas de photo, la touche montre l'heure et la date.
    public sealed class Telephone : IDisposable
    {
        // Drapeaux d'une notification permanente ou d'un résumé de groupe : jamais comptée comme un vrai message.
        private static readonly String[] DrapeauxPermanents = ["GROUP_SUMMARY", "ONGOING_EVENT", "FOREGROUND_SERVICE", "NO_CLEAR"];

        private static readonly String Local = Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? "";
        // Hors d'AppData : les applis du Store (Codex) ne voient pas AppData\Local d'un autre programme ; le fichier collé
        // leur arrivait vide (0 octet) et la photo n'était pas jointe. Le profil (~\.nexus) leur est lisible.
        private static readonly String Maison = Environment.GetEnvironmentVariable("USERPROFILE") ?? "";
        internal String Cache { private get; init; } = Path.Combine(Maison, ".nexus", "trinite", "photos");

        // Dossiers que le téléphone surveille pour prévenir d'une nouvelle image (inotifyd : écriture finie, renommage).
        private static readonly String[] DossiersTelephone = ["/sdcard/DCIM/Camera", "/sdcard/DCIM/Screenshots", "/sdcard/Pictures/Screenshots"];

        // Formats que le presse-papiers sait décoder (System.Drawing : ni WebP ni HEIC).
        private static readonly String[] Images = [".jpg", ".jpeg", ".png"];

        // Vignette provisoire que le téléphone écrit juste avant la vraie capture (« thumbnail_Screenshot_… »).
        private const String Vignette = "thumbnail_";

        // Les images de ces dossiers, extension en majuscules ou non : ls -t les trie toutes ensemble, la plus récente
        // d'abord ; stat donne la date, la taille et le dernier changement (à la nanoseconde) de celle-là, puis son chemin.
        // En tête, le numéro de série de l'appareil qui répond : la photo est la sienne, quoi que dise la liaison.
        internal static readonly String CommandeDerniere =
            "getprop ro.serialno; ls -t " + String.Join(" ", DossiersTelephone.SelectMany(d => Images.Select(e =>
                $"{d}/*.{String.Concat(e.Skip(1).Select(c => $"[{c}{Char.ToUpperInvariant(c)}]"))}")))
            + $" 2>/dev/null | grep -v /{Vignette} | head -1 | while IFS= read -r f; do stat -c '%Y %s %z %n' \\\"$f\\\"; done";

        // Fichier annoncé par la veille à prendre pour une photo : ni caché (écriture en cours), ni vignette.
        internal static Boolean EstPhoto(String nom) =>
            !nom.StartsWith('.') && !nom.StartsWith(Vignette, StringComparison.Ordinal) && Images.Contains(Path.GetExtension(nom).ToLowerInvariant());

        internal String WifiNote { private get; init; } = Path.Combine(Maison, ".nexus", "nexus-android", "wifi.json");

        // Remplacés par les tests : l'heure, la recherche d'adb, son lancement et le suivi de son serveur. adb est cherché à
        // chaque tour, jamais retenu : une mise à jour de scrcpy, dont le dossier du PATH porte la version, a supprimé celui
        // que le pad avait retenu, et plus aucune photo n'arrivait jusqu'à la relance du service Logi (30/12).
        internal Func<String?> Trouver { private get; init; } = TrouverAdb;
        internal Func<DateTime> Maintenant { private get; init; } = () => DateTime.UtcNow;
        internal Func<String, String, Int32, (Int32 Code, String Sortie)> Lancer { private get; init; } = Executer;
        internal SuiviAdb Suivi { get; init; } = new(SuiviAdb.Port(Environment.GetEnvironmentVariable("ADB_SERVER_SOCKET"),
            Environment.GetEnvironmentVariable("ANDROID_ADB_SERVER_ADDRESS"), Environment.GetEnvironmentVariable("ANDROID_ADB_SERVER_PORT")));

        private readonly Object _copie = new();
        private readonly Object _connexion = new();
        private DateTime _absentJusque = DateTime.MinValue;
        private Boolean _absent; // la dernière recherche n'a pas trouvé le téléphone
        private Boolean _muet; // adb n'a pas répondu à cette recherche : l'absence n'est pas sûre
        private DateTime _cherche = DateTime.MinValue; // dernière recherche par adb.exe
        private Note? _noteLue; // téléphone noté à cette recherche
        private readonly Object _lecture = new();
        private Note? _choisi; // dernier choix lu dans la note
        private readonly HashSet<String> _echouees = []; // adresses essayées en vain depuis la dernière liaison
        private String? _reconnue; // liaison Wi-Fi reconnue à son numéro de série, sur un port autre que celui noté
        private Process? _veilleur;
        private volatile Boolean _fini;

        public Photo? Derniere { get; private set; }

        // Notifications en attente sur le téléphone : mails (Gmail) et messages (Google Messages, SMS et RCS ; le fichier des
        // SMS ne voit pas les RCS), résumés de groupe exclus. Un seul appel adb, filtré sur le téléphone. Null : pas de
        // téléphone joignable.
        public (Int32 Mails, Int32 Messages)? Notifications()
        {
            var adb = this.Trouver();
            var serie = adb is null ? null : this.Connecter(adb);
            if (adb is null || serie is null)
            {
                return null;
            }

            var (code, sortie) = this.Lancer(adb,
                $"-s {serie} shell \"dumpsys notification --noredact | grep -E 'StatusBarNotification\\(pkg=com.google.android.(gm|apps.messaging) '\"", 8000);
            if (code is not (0 or 1)) // 1 : grep sans résultat
            {
                return null;
            }

            // Vrais mails et messages seulement : catégorie email ou msg, ni résumé de groupe ni notification permanente (le
            // service « Messages pour le Web » en tient deux, comptées comme messages, 25/10). Seuls les premiers drapeaux
            // de la ligne sont ceux de la notification (sa version publique suit).
            Boolean Vraie(String l, String categorie)
            {
                var drapeaux = System.Text.RegularExpressions.Regex.Match(l, @"flags=(\S*)").Groups[1].Value;
                return l.Contains($"category={categorie}", StringComparison.Ordinal)
                    && !DrapeauxPermanents.Any(drapeaux.Contains);
            }

            var lignes = sortie.Split('\n');
            return (lignes.Count(l => l.Contains("pkg=com.google.android.gm ", StringComparison.Ordinal) && Vraie(l, "email")),
                lignes.Count(l => l.Contains("pkg=com.google.android.apps.messaging ", StringComparison.Ordinal) && Vraie(l, "msg")));
        }

        // Le tour de 3 s est le filet de la veille (inotifyd) : tant qu'elle écoute, le téléphone prévient lui-même et le
        // filet ne sonde plus que toutes les 30 s (photo supprimée, événement manqué). Avant, « adb devices » puis « ls »
        // partaient toutes les 3 s en plus de la veille : deux processus et un aller-retour radio, environ 57 000 par jour.
        internal volatile Boolean _ecoute;
        private DateTime _sonde = DateTime.MinValue;

        internal static Boolean FiletDu(Boolean ecoute, TimeSpan depuisLaSonde) => !ecoute || depuisLaSonde >= TimeSpan.FromSeconds(30);

        // Note changée (autre téléphone choisi) : relevé aussitôt, sans attendre les 30 s.
        public Boolean FiletDu() => FiletDu(this._ecoute, DateTime.UtcNow - this._sonde) || this.LireNote() != this._noteLue;

        // Le Wi-Fi du téléphone décroche plusieurs fois par jour, quelques secondes : la touche passait à l'heure puis
        // reprenait la même photo (152 fois en 36 jours, 21/12), et un appui entre les deux ouvrait le centre de
        // notifications. La photo, déjà copiée sur le PC, reste donc sur la touche et se colle pendant une coupure courte.
        internal static readonly TimeSpan CoupureToleree = TimeSpan.FromMinutes(10);

        private DateTime _vu = DateTime.MinValue; // dernière liaison avec le téléphone

        internal static Boolean Perdu(TimeSpan depuisLaLiaison) => depuisLaLiaison >= CoupureToleree;

        public void Rafraichir()
        {
            this._sonde = DateTime.UtcNow;
            var adb = this.Trouver();
            if (this.Derniere is { } montree && !this.Collable(montree))
            {
                this.Derniere = null; // autre téléphone choisi, même absent ou sans photo
            }

            var serie = adb is null ? null : this.Connecter(adb);
            var sortie = adb is null || serie is null ? "" : this.Lancer(adb, $"-s {serie} shell \"{CommandeDerniere}\"", 8000).Sortie;
            var numero = sortie.Split('\n')[0].Trim();
            if (adb is null || serie is null || !this.EstChoisi(numero))
            {
                if (Perdu(DateTime.UtcNow - this._vu))
                {
                    this.Derniere = null; // plus de téléphone : la touche passe à l'heure
                }

                return;
            }

            this._vu = DateTime.UtcNow;

            var trouvee = System.Text.RegularExpressions.Regex.Match(sortie, @"^(\d+ \d+ [^/]*)(/sdcard/.*\S)\s*$", System.Text.RegularExpressions.RegexOptions.Multiline);
            if (!trouvee.Success)
            {
                return;
            }

            // Empreinte du téléphone, des dates, de la taille et du chemin dans le nom de la copie : une image recadrée ou
            // masquée puis enregistrée sous le même nom, ou celle d'un autre téléphone, est une autre photo, sans toucher à la
            // copie d'avant, peut-être encore dans le presse-papiers. Le numéro de série n'y est pas lisible (nom collé).
            var chemin = trouvee.Groups[2].Value;
            var nom = chemin["/sdcard/".Length..].Replace('/', '_');
            var empreinte = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes($"{numero}\n{trouvee.Groups[1].Value}{chemin}")))[..16];
            var local = Path.Combine(this.Cache, $"{Path.GetFileNameWithoutExtension(nom)}-{empreinte}{Path.GetExtension(nom)}");
            if (local == this.Derniere?.Fichier)
            {
                return;
            }

            Directory.CreateDirectory(this.Cache);
            // Rapatriée sous un nom provisoire puis renommée entière : un autre lecteur (le plugin pendant son
            // rechargement) ne lit jamais une photo à moitié écrite.
            if (!File.Exists(local))
            {
                var partiel = $"{local}.{Guid.NewGuid():N}.part";
                if (this.Lancer(adb, $"-s {serie} pull \"{chemin}\" \"{partiel}\"", 60000).Code != 0)
                {
                    File.Delete(partiel);
                    return;
                }

                try
                {
                    File.Move(partiel, local);
                }
                catch (IOException)
                {
                    File.Delete(partiel); // déjà rapatriée par l'autre lecteur
                }
            }

            // Les 5 dernières, et toujours celle de la touche (peut-être encore dans le presse-papiers).
#if POSTE
            var garde = new[] { this.Derniere?.Fichier, local };
#else
            var garde = new[] { this.Derniere?.Fichier, this._copiee, local };
#endif
            Elaguer(this.Cache, garde, DateTime.UtcNow);
            var photo = new Photo(local, Miniature(local), numero);
            this.Derniere = this.Collable(photo) ? photo : null; // un autre téléphone a pu être choisi pendant le rapatriement
            if (this.Derniere is null)
            {
                return;
            }

            Mesurer(chemin);
#if !POSTE
            if (this.Preparee(local) is null)
            {
                this.Preparer(photo);
            }
#endif
        }

        // Cache des photos : les 5 dernières et celles gardées. Un rapatriement en cours (.part) n'est jamais touché ; un
        // .part de plus de 10 min est celui d'un plugin arrêté en plein « adb pull » (le service Logi est relancé à chaque
        // extinction de l'écran) : personne ne le reprend, et plusieurs Mo restaient à chaque fois (une photo de 5,5 Mo
        // le 30/11).
        internal static void Elaguer(String cache, IEnumerable<String?> garde, DateTime maintenantUtc)
        {
            var fichiers = new DirectoryInfo(cache).EnumerateFiles().ToList();
            var vieux = fichiers.Where(f => f.Extension != ".part" && !garde.Contains(f.FullName))
                .OrderByDescending(f => f.LastWriteTimeUtc).Skip(5)
                .Concat(fichiers.Where(f => f.Extension == ".part" && maintenantUtc - f.LastWriteTimeUtc > TimeSpan.FromMinutes(10)));
            foreach (var fichier in vieux)
            {
                try
                {
                    fichier.Delete();
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // encore ouverte (presse-papiers) : supprimée à la prochaine photo
                }
            }
        }

        // Délai entre la prise (heure dans le nom : 20261023_163347.jpg) et l'arrivée sur la touche, au journal.
        private static void Mesurer(String chemin)
        {
            var m = System.Text.RegularExpressions.Regex.Match(Path.GetFileName(chemin), @"(\d{8})_(\d{6})");
            if (m.Success && DateTime.TryParseExact(m.Groups[1].Value + m.Groups[2].Value, "yyyyMMddHHmmss",
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeLocal, out var prise))
            {
                PluginLog.Info($"photo {Path.GetFileName(chemin)} sur la touche {(DateTime.Now - prise).TotalSeconds:0.0} s après la prise");
            }
        }

        // Le téléphone prévient dès qu'une image est écrite (inotifyd, sur une liaison adb gardée ouverte) : nouvelle()
        // est appelé aussitôt, sans attendre le tour suivant. Relancé tant que le plugin vit ; sans liaison, le tour
        // toutes les 3 s reste le filet.
        public void Veiller(Action nouvelle)
        {
            var fil = new System.Threading.Thread(() =>
            {
                while (!this._fini)
                {
                    try
                    {
                        var adb = this.Trouver();
                        var note = this.LireNote();
                        var serie = adb is null ? null : this.Connecter(adb);
                        if (adb is not null && serie is not null
                            && DossiersTelephone.Where(d => this.Lancer(adb, $"-s {serie} shell ls -d {d}", 5000).Sortie.Trim() == d).ToArray() is { Length: > 0 } dossiers)
                        {
                            this.Ecouter(adb, serie, note?.Numero, dossiers, nouvelle);
                        }
                    }
                    catch (Exception e)
                    {
                        PluginLog.Error(e, "veille des photos du téléphone");
                    }

                    System.Threading.Thread.Sleep(5000);
                }
            })
            { IsBackground = true, Name = "veille des photos" };
            fil.Start();
        }

        internal void Ecouter(String adb, String serie, String? numero, String[] dossiers, Action nouvelle)
        {
            // w : écriture terminée ; m : fichier arrivé par renommage (photo écrite à part puis déplacée).
            var cibles = String.Join(" ", dossiers.Select(d => d + ":wm"));
            using var p = Process.Start(new ProcessStartInfo(adb, $"-s {serie} shell inotifyd - {cibles}")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            }) ?? throw new IOException("adb ne démarre pas.");
            this._veilleur = p;
            this._ecoute = true;
            try
            {
                nouvelle(); // la liaison a pu consommer un changement de téléphone : le filet attendrait 30 s
                String? ligne;
                // Relu une fois le veilleur enregistré : un choix fait juste avant n'a trouvé aucun processus à arrêter.
                while (!this._fini && this.LireNote()?.Numero == numero && (ligne = p.StandardOutput.ReadLine()) is not null)
                {
                    // « w<TAB>/sdcard/DCIM/Camera<TAB>20261023_163347.jpg »
                    var nom = ligne.Split('\t').LastOrDefault() ?? "";
                    if (EstPhoto(nom))
                    {
                        nouvelle();
                    }
                }
            }
            finally
            {
                this._ecoute = false; // liaison perdue : le filet reprend toutes les 3 s
            }

            if (!p.HasExited)
            {
                p.Kill(true);
            }
        }

#if !POSTE
        // Image et fichier dans le presse-papiers (PressePapiers : API Win32, sans processus).
        private String? _copiee; // fichier publié dans le presse-papiers : jamais élagué

        // L'image publiée est encore celle du presse-papiers : rien d'autre n'y a été copié depuis.
        public Boolean? EncoreCopiee() => this._copiee is { } fichier ? PressePapiers.Tient(fichier) : false;

        public Boolean Copier()
        {
            var photo = this.Derniere;
            if (photo is null || !File.Exists(photo.Fichier))
            {
                return false;
            }

            // Préparée dès l'arrivée sur la touche (Rafraichir) : l'appui ne fait plus que la poser dans le presse-papiers.
            var reduite = this.Preparee(photo.Fichier) ?? this.Preparer(photo);
            return reduite is not null && this.Collable(photo) && this.Publier(reduite, "Photo");
        }

        // Copie réduite pour l'IA (ImageIa : WebP, ≤ 2000 px, ≤ 3 Mo), toujours dans le cache (lisible des applis du
        // Store), jamais à côté d'une image du PC de l'utilisateur. L'original reste sur le téléphone. Null : illisible.
        private String? Preparer(Photo photo)
        {
            try
            {
                Directory.CreateDirectory(this.Cache);
                var reduite = ImageIa.Ecrire(photo.Fichier, this.BaseIa(photo.Fichier));
                if (reduite is null)
                {
                    PluginLog.Warning("Photo : image illisible ou trop lourde même réduite");
                }

                return reduite;
            }
            catch (Exception e)
            {
                PluginLog.Error(e, "Photo : image réduite pour l'IA");
                return null;
            }
        }

        private String BaseIa(String fichier) => Path.Combine(this.Cache, Path.GetFileNameWithoutExtension(fichier) + "-ia");

        // WebP déjà préparé pour cette photo (écrit après elle), sinon null.
        private String? Preparee(String fichier)
        {
            var webp = new FileInfo(this.BaseIa(fichier) + ".webp");
            return webp.Exists && webp.Length > 0 && webp.LastWriteTimeUtc >= File.GetLastWriteTimeUtc(fichier) ? webp.FullName : null;
        }

        // Une image réduite pour l'IA (photo, capture d'écran) dans le presse-papiers : le fichier WebP pour les IA (elles le
        // joignent par son nom), son image pour les autres applis.
        public Boolean Publier(String reduite, String geste)
        {
            this._copiee = reduite;
            lock (this._copie)
            {
                try
                {
                    return PressePapiers.Poser(reduite);
                }
                catch (Exception e)
                {
                    PluginLog.Error(e, $"{geste} : presse-papiers");
                    return false;
                }
            }
        }
#endif

        public void Dispose()
        {
            this._fini = true;
            this.Suivi.Dispose();
            this.ArreterVeilleur();
        }

        private void ArreterVeilleur()
        {
            try
            {
                this._veilleur?.Kill(true);
            }
            catch (Exception)
            {
                // déjà sorti
            }
        }

        // Miniature carrée 116 px, recadrée au centre et redressée selon l'orientation EXIF.
        public static BitmapImage? Miniature(String fichier)
        {
            try
            {
                var octets = File.ReadAllBytes(fichier);
                using var source = BitmapImage.FromArray(octets);
                var rotation = Orientation(octets) switch
                {
                    3 => BitmapRotation.Rotate180,
                    6 => BitmapRotation.Rotate90,
                    8 => BitmapRotation.Rotate270,
                    _ => BitmapRotation.None,
                };
                var tourne = rotation is BitmapRotation.Rotate90 or BitmapRotation.Rotate270;
                Double l = tourne ? source.Height : source.Width, h = tourne ? source.Width : source.Height;
                var echelle = Rendu.T / Math.Min(l, h);
                Int32 lw = (Int32)Math.Ceiling(source.Width * echelle), lh = (Int32)Math.Ceiling(source.Height * echelle);
                using var b = new BitmapBuilder(Rendu.T, Rendu.T);
                b.Clear(BitmapColor.Black);
                // Avec une rotation, le rectangle donné est celui de l'image redressée : ses côtés sont permutés.
                // 4 px de plus : l'arrondi de la rotation laissait une colonne noire sur le bord droit.
                Int32 dl = (tourne ? lh : lw) + 4, dh = (tourne ? lw : lh) + 4;
                b.DrawImage(source, (Rendu.T - dl) / 2, (Rendu.T - dh) / 2, dl, dh, rotation);
                return BitmapImage.FromArray(b.ToArray(BitmapImageFormat.Png));
            }
            catch (Exception e)
            {
                PluginLog.Error(e, "miniature de la photo");
                return null;
            }
        }

        // Orientation EXIF (balise 0x0112) d'un JPEG, 1 par défaut.
        private static Int32 Orientation(Byte[] o)
        {
            for (var i = 2; i + 10 < o.Length && i < 65536; i++)
            {
                if (o[i] != 0xFF || o[i + 1] != 0xE1 || o[i + 4] != (Byte)'E' || o[i + 5] != (Byte)'x')
                {
                    continue;
                }

                var tiff = i + 10;
                var le = o[tiff] == (Byte)'I';
                Int32 Lire16(Int32 k) => le ? o[k] | (o[k + 1] << 8) : (o[k] << 8) | o[k + 1];
                Int32 Lire32(Int32 k) => le ? o[k] | (o[k + 1] << 8) | (o[k + 2] << 16) | (o[k + 3] << 24) : (o[k] << 24) | (o[k + 1] << 16) | (o[k + 2] << 8) | o[k + 3];
                var ifd = tiff + Lire32(tiff + 4);
                var n = Lire16(ifd);
                for (var e = 0; e < n; e++)
                {
                    var entree = ifd + 2 + e * 12;
                    if (Lire16(entree) == 0x0112)
                    {
                        return Lire16(entree + 8);
                    }
                }

                return 1;
            }

            return 1;
        }

        // Le téléphone de l'utilisateur (numéro noté par nexus-android) : USB d'abord, sinon son adresse Wi-Fi notée.
        // Absent : nouvel essai dans 2 min, pour ne pas relancer un adb connect toutes les 3 s ; un port nouvellement
        // annoncé est essayé tout de suite (AEssayer).
        // Une seule reconnexion à la fois : le veilleur et le tour de 3 s se coupaient la liaison (disconnect de l'un).
        internal String? Connecter(String adb)
        {
            lock (this._connexion)
            {
                if (this.LireNote() is not { } note)
                {
                    return null;
                }

                if (note.Numero != this._noteLue?.Numero)
                {
                    this._reconnue = null; // numéro de série à revérifier
                    this.ArreterVeilleur(); // la veille reprend sur le nouveau téléphone
                }

                var (maintenant, change) = (this.Maintenant(), this.Suivi.Change() || note != this._noteLue);
                if (this._absent && !this._ecoute && !change && !AChercher(maintenant, this._absentJusque, this._cherche, this.Suivi.Actif && !this._muet))
                {
                    return null;
                }

                (this._cherche, this._noteLue, this._muet) = (maintenant, note, false);
                var serie = this.ConnecterSeul(adb, note);
                this._absent = serie is null;
                if (this._absent)
                {
                    this.Suivi.Ouvrir(); // après adb.exe, qui a démarré le serveur au besoin
                }

                return serie;
            }
        }

        // Téléphone absent et rien de changé : le serveur adb prévient (SuiviAdb), adb.exe n'est relancé qu'à la fin des
        // 2 min d'attente. Sans ce suivi (serveur arrêté, adb ancien) ou si adb n'a pas répondu, toutes les 15 s. Avant,
        // chaque tour lançait « adb devices » et « adb mdns services », sans fin : environ 250 liaisons fermées en attente sur le port 5037 (22/12).
        // Pas d'espacement tant que la veille écoute : la liaison vit, « absent » vient d'un délai dépassé, et la photo que le
        // téléphone annonce se cherche aussitôt (le filet ne passe alors que toutes les 30 s).
        internal static Boolean AChercher(DateTime maintenant, DateTime absentJusque, DateTime cherche, Boolean suivi) =>
            maintenant >= absentJusque || (!suivi && maintenant - cherche >= TimeSpan.FromSeconds(15));

        // Téléphone choisi dans nexus-android, et l'adresse de son débogage sans fil. Numero null : aucun n'a encore été choisi,
        // le premier appareil branché convient.
        private sealed record Note(String? Numero, String? Adresse);

        // Le téléphone noté à cet instant. Note illisible (en cours d'écriture, tronquée) ou retirée : le dernier choix lu tient ;
        // illisible sans choix déjà lu : null, aucun appareil ne convient.
        private Note? LireNote()
        {
            lock (this._lecture)
            {
                try
                {
                    // Partagée : nexus-android la remplace pendant cette lecture sans être refusé.
                    using var flux = new FileStream(this.WifiNote, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var note = JsonDocument.Parse(flux);
                    String? Texte(String nom) => note.RootElement.TryGetProperty(nom, out var v) && v.GetString()?.Trim() is { Length: > 0 } texte ? texte : null;
                    if ((Texte("serialno") ?? Texte("usb")) is { } numero)
                    {
                        this._choisi = new(numero, Texte("address"));
                    }

                    return this._choisi;
                }
                catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
                {
                    return this._choisi ?? new(null, null);
                }
                catch (Exception)
                {
                    return this._choisi;
                }
            }
        }

        private Boolean EstChoisi(String numero) => this.LireNote() is { } note && (note.Numero is null || note.Numero == numero);

        // Photo du téléphone noté à cet instant : la seule publiée sur la touche et collée.
        internal Boolean Collable(Photo photo) => this.EstChoisi(photo.Telephone);

        private String? ConnecterSeul(String adb, Note note)
        {
            var (connu, adresse) = note;

            String Demander(String arguments, Int32 delai = 5000)
            {
                var (code, sortie) = this.Lancer(adb, arguments, delai);
                this._muet |= code != 0;
                return sortie;
            }

            List<String[]> appareils = [];
            String? Present()
            {
                appareils = Demander("devices").Split('\n').Skip(1)
                    .Select(l => l.Split('\t', StringSplitOptions.TrimEntries)).Where(l => l.Length == 2).ToList();
                var prets = appareils.Where(l => l[1] == "device").Select(l => l[0]).ToList();
                return prets.FirstOrDefault(l => l == connu) ?? prets.FirstOrDefault(l => l == adresse)
                    ?? prets.FirstOrDefault(l => connu is not null && l.Contains($"adb-{connu}", StringComparison.Ordinal))
                    // Port du débogage sans fil changé (redémarrage, Wi-Fi retrouvé) : liaison déjà ouverte sur un autre
                    // port, reconnue à son numéro de série. Sans ça, chaque tour la coupait puis la rouvrait (24/10 :
                    // notification « Débogage sans fil connecté » toutes les 3 s sur le téléphone).
                    // Liaison déjà reconnue retenue : un seul getprop par nouveau port, pas un par tour.
                    ?? prets.FirstOrDefault(l => connu is not null && l == this._reconnue)
                    ?? (this._reconnue = prets.FirstOrDefault(l => connu is not null && l.Contains(':', StringComparison.Ordinal)
                        && Demander($"-s {l} shell getprop ro.serialno").Trim() == connu))
                    ?? (connu is null ? prets.FirstOrDefault() : null);
            }

            var serie = Present();
            if (serie is not null)
            {
                this._echouees.Clear();
                return serie;
            }

            var enAttente = this.Maintenant() < this._absentJusque;
            // Liaison Wi-Fi endormie (« offline », vu sur un téléphone après une veille) : la relancer d'abord.
            if (!enAttente && appareils.Any(l => l[1] == "offline"))
            {
                this.Lancer(adb, "reconnect offline", 10000);
                System.Threading.Thread.Sleep(1500);
                serie = Present();
            }

            // Annonce mDNS du téléphone (son nom porte son numéro de série), lue au serveur adb du PC sans rien envoyer au
            // téléphone : lue aussi pendant l'attente, où seul un port nouveau est essayé.
            var annonces = connu is null ? Array.Empty<String>() : Annonces(Demander("mdns services", 10000), connu);
            var candidates = AEssayer(adresse, annonces, this._echouees, enAttente);
            if (serie is null && enAttente && candidates.Count == 0)
            {
                return null;
            }

            foreach (var candidate in candidates.TakeWhile(_ => serie is null))
            {
                if (appareils.Any(l => l[0] == candidate && l[1] == "device"))
                {
                    continue; // liaison vivante (un autre appareil) : jamais coupée
                }

                this.Lancer(adb, $"disconnect {candidate}", 5000); // une liaison morte sur cette adresse bloquerait connect
                this.Lancer(adb, $"connect {candidate}", 8000);
                serie = Present(); // jamais un appareil qui répond à cette adresse sans être reconnu
            }

            if (serie is null)
            {
                this._echouees.UnionWith(candidates);
                if (!enAttente)
                {
                    this._absentJusque = this.Maintenant().AddMinutes(2);
                }
            }
            else
            {
                this._echouees.Clear();
            }

            return serie;
        }

        // Adresses « ip:port » que le téléphone de ce numéro de série annonce pour le débogage sans fil (adb mdns services).
        public static String[] Annonces(String sortieMdns, String serie) => sortieMdns.Split('\n')
            .Where(l => l.Contains($"adb-{serie}", StringComparison.Ordinal) && l.Contains("_adb-tls-connect", StringComparison.Ordinal))
            .Select(l => System.Text.RegularExpressions.Regex.Match(l, @"(\d+\.\d+\.\d+\.\d+:\d+)").Value)
            .Where(a => a.Length > 0).Distinct().ToArray();

        // Adresses à essayer pour retrouver le téléphone : l'adresse notée puis ses annonces mDNS. Pendant les 2 min d'attente
        // après un échec, seules les annonces jamais essayées en vain : un Wi-Fi qui décroche fait repartir le débogage
        // sans fil sur un nouveau port, et le pad le suit dès l'annonce au lieu d'attendre la fin des 2 min (15/11 : deux
        // décrochages en 45 s, photo sur la touche 77 s après la prise). Un port déjà essayé en vain n'est pas relancé
        // toutes les 3 s.
        public static List<String> AEssayer(String? adresse, IEnumerable<String> annonces, ISet<String> echouees, Boolean enAttente)
        {
            var toutes = new List<String>();
            if (adresse is not null && !enAttente)
            {
                toutes.Add(adresse);
            }

            toutes.AddRange(annonces.Where(a => a != adresse && !(enAttente && echouees.Contains(a))));
            return toutes.Distinct().ToList();
        }

        // Même adb que nexus-android (celui du PATH, sinon Platform Tools) : deux versions d'adb se coupent leur serveur.
        private static String? TrouverAdb()
        {
            var chemin = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                .Select(d => Path.Combine(d.Trim(), "adb.exe")).FirstOrDefault(File.Exists);
            var paquets = Path.Combine(Local, "Microsoft", "WinGet", "Packages");
            return chemin ?? (Directory.Exists(paquets)
                ? Directory.EnumerateDirectories(paquets, "Google.PlatformTools_*").Select(d => Path.Combine(d, "platform-tools", "adb.exe")).FirstOrDefault(File.Exists)
                : null);
        }

        internal static (Int32 Code, String Sortie) Executer(String exe, String arguments, Int32 delai)
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo(exe, arguments)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    // adb écrit en UTF-8, quelle que soit la langue de Windows : sans console (service Logi), .NET lisait
                    // en ANSI et une capture nommée d'après une appli accentuée ne pouvait jamais être rapatriée.
                    StandardOutputEncoding = System.Text.Encoding.UTF8,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                }) ?? throw new IOException("Le programme ne démarre pas.");
                var sortie = p.StandardOutput.ReadToEndAsync();
                _ = p.StandardError.ReadToEndAsync(); // lue et jetée : un tube d'erreurs plein bloquerait adb
                if (!p.WaitForExit(delai))
                {
                    p.Kill(true);
                    return (-1, "");
                }

                return (p.ExitCode, sortie.GetAwaiter().GetResult());
            }
            catch (Exception)
            {
                return (-1, "");
            }
        }
    }
}
