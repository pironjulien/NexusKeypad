namespace Loupedeck.TrinitePlugin
{
    using System;
    using System.Diagnostics;
    using System.Linq;
    using System.Runtime.InteropServices;

    // Page 2 du pad : l'état du poste, lu sur place (aucun réseau, aucun processus lancé) et seulement quand la page est
    // affichée. Volume par l'API audio de Windows, processeur et mémoire par le noyau.
    // Volume : niveau réglé (0 à 1) ; Son : crête du signal en ce moment (0 à 1) ; null : pas de périphérique.
    // Mails, Messages : non-lus lus dans le titre de la fenêtre Gmail ou Messages du PC si elle est ouverte (ils font foi),
    // sinon notifications en attente sur le téléphone (null : ni fenêtre ni téléphone, pas de pastille).
    public sealed record Poste(Double? Volume, Boolean SonCoupe, Double Son, Double Processeur, Double Memoire)
    {
        public Int32? Mails { get; init; }
        public Int32? Messages { get; init; }
    }

    public static class Releve
    {
        private static readonly Object Verrou = new(); // animation et gestes relisent le poste
        private static (Int64 Repos, Int64 Total) _temps;
        private static Double _processeur;
        private static Int64 _lu;

        // Points audio (volume et crête) de la sortie par défaut, gardés : relus 4 fois par seconde, ils ne sont recréés
        // que toutes les 2 s (le périphérique par défaut peut changer). Une case par flux ; seul le son (0) sert depuis
        // que la touche du micro est retirée de la page 2.
        private static readonly (IAudioEndpointVolume Volume, IAudioMeterInformation Crete)?[] Points = new (IAudioEndpointVolume, IAudioMeterInformation)?[1];
        private static Int64 _points = Int64.MinValue / 2;

        // Un relevé complet : quelques appels COM et noyau, sans attente.
        public static Poste Lire()
        {
            lock (Verrou)
            {
                Rouvrir();
                var (volume, coupe, son) = Audio(0);
                return new(volume, coupe, son, Processeur(), Memoire());
            }
        }

        // Points de plus de 2 s : libérés puis rouverts sur la sortie par défaut du moment. Appelé sous le verrou.
        private static void Rouvrir(Boolean maintenant = false)
        {
            if (!maintenant && Environment.TickCount64 - _points <= 2000)
            {
                return;
            }

            if (Points[0] is var (ancien, ancienneCrete))
            {
                Liberer(ancien);
                Liberer(ancienneCrete);
            }

            Points[0] = Sortie();
            _points = Environment.TickCount64;
        }

        private static void Liberer(Object point)
        {
            if (Marshal.IsComObject(point)) { Marshal.ReleaseComObject(point); }
        }

        // Ouvre la sortie par défaut ; remplacé par les tests, qui ne coupent jamais le vrai son.
        internal static Func<(IAudioEndpointVolume Volume, IAudioMeterInformation Crete)?> Sortie { get; set; } = () => Ouvrir(0);

        // Coupe ou rétablit le son (flux 0, la sortie par défaut) ; vrai si c'est fait.
        public static Boolean Basculer(Int32 flux)
        {
            try
            {
                lock (Verrou)
                {
                    // La sortie de l'appui même : les points gardés peuvent être ceux d'une autre, encore branchée ou disparue
                    // (écran HDMI éteint avec son audio).
                    Rouvrir(maintenant: true);
                    if (Points[flux] is not { Volume: var volume })
                    {
                        return false;
                    }

                    Marshal.ThrowExceptionForHR(volume.GetMute(out var coupe));
                    var contexte = Guid.Empty;
                    Marshal.ThrowExceptionForHR(volume.SetMute(!coupe, ref contexte));
                    return true;
                }
            }
            catch (Exception e)
            {
                PluginLog.Error(e, "son coupé ou rétabli");
                return false;
            }
        }

        // Volume et crête d'un flux par défaut (0 : sortie), par ses points gardés. Pas de périphérique :
        // (null, false, 0).
        private static (Double?, Boolean, Double) Audio(Int32 flux)
        {
            try
            {
                if (Points[flux] is not var (volume, crete))
                {
                    return (null, false, 0);
                }

                Marshal.ThrowExceptionForHR(volume.GetMasterVolumeLevelScalar(out var niveau));
                Marshal.ThrowExceptionForHR(volume.GetMute(out var coupe));
                Marshal.ThrowExceptionForHR(crete.GetPeakValue(out var pic));
                return (niveau, coupe, pic);
            }
            catch (Exception)
            {
                return (null, false, 0); // périphérique débranché ou en train de changer : rouvert au plus dans 2 s
            }
        }

        // Points audio du périphérique par défaut d'un flux ; null s'il n'y en a pas.
        private static (IAudioEndpointVolume Volume, IAudioMeterInformation Crete)? Ouvrir(Int32 flux)
        {
            IMMDeviceEnumerator? enumerateur = null;
            IMMDevice? peripherique = null;
            try
            {
                enumerateur = (IMMDeviceEnumerator)new MMDeviceEnumerator();
                if (enumerateur.GetDefaultAudioEndpoint(flux, 0, out peripherique) != 0) // 0 : eConsole
                {
                    return null;
                }

                var idVolume = typeof(IAudioEndpointVolume).GUID;
                var idCrete = typeof(IAudioMeterInformation).GUID;
                Marshal.ThrowExceptionForHR(peripherique.Activate(ref idVolume, 1, IntPtr.Zero, out var v)); // 1 : CLSCTX_INPROC_SERVER
                Marshal.ThrowExceptionForHR(peripherique.Activate(ref idCrete, 1, IntPtr.Zero, out var m));
                return ((IAudioEndpointVolume)v, (IAudioMeterInformation)m);
            }
            catch (Exception)
            {
                return null;
            }
            finally
            {
                // Seuls les points servent ensuite : énumérateur et périphérique libérés aussitôt (relecture d'Antigravity).
                if (peripherique is not null)
                {
                    Marshal.ReleaseComObject(peripherique);
                }

                if (enumerateur is not null)
                {
                    Marshal.ReleaseComObject(enumerateur);
                }
            }
        }

        // Part du processeur occupée depuis le relevé précédent (au plus toutes les 0,5 s, sinon la dernière valeur).
        private static Double Processeur()
        {
            if (Environment.TickCount64 - _lu < 500 || !GetSystemTimes(out var repos, out var noyau, out var utilisateur))
            {
                return _processeur;
            }

            var total = noyau + utilisateur; // le temps noyau compte déjà le repos
            var (dRepos, dTotal) = (repos - _temps.Repos, total - _temps.Total);
            if (_temps.Total != 0 && dTotal > 0)
            {
                _processeur = Math.Clamp(1 - dRepos / (Double)dTotal, 0, 1);
            }

            _temps = (repos, total);
            _lu = Environment.TickCount64;
            return _processeur;
        }

        private static Double Memoire()
        {
            var etat = new MEMORYSTATUSEX { dwLength = (UInt32)Marshal.SizeOf<MEMORYSTATUSEX>() };
            return GlobalMemoryStatusEx(ref etat) ? etat.dwMemoryLoad / 100.0 : 0;
        }

        // Touches multimédia de Windows (volume moins, plus) : Windows règle le volume et l'affiche.
        public static void Media(Byte touche)
        {
            keybd_event(touche, 0, 1, UIntPtr.Zero); // 1 : KEYEVENTF_EXTENDEDKEY
            keybd_event(touche, 0, 3, UIntPtr.Zero); // + KEYEVENTF_KEYUP
        }

        public const Byte VolumeMoins = 0xAE;
        public const Byte VolumePlus = 0xAF;

        // Issue d'une page de mises à jour : installation lancée (bouton cliqué puis disparu), déjà à jour (texte « à jour »
        // lu), inconnue (rien de prouvé dans le délai), échec (fenêtre ou bouton introuvable, erreur), annulée (plugin
        // arrêté). Seules les deux premières valent un succès sur la touche (relecture de Codex, 25/10).
        public enum IssueMiseAJour { Lancee, AJour, Inconnue, Echec, Annulee }

        // Touche des mises à jour : TOUT mettre à jour d'un appui, sans rien amener au premier plan. Rechercher seulement ne
        // suffisait pas : le Store et Windows Update proposaient ensuite leurs mises à jour sans les installer (25/10).
        // Aucune API sans droits d'administrateur (Store : E_ACCESSDENIED ; Windows Update : installation réservée aux
        // administrateurs) : leurs boutons sont cliqués par UI Automation, Windows Update sur la moitié gauche de l'écran de
        // l'appui et le Store sur la droite ; à jour, fermées. Le pad ne clique jamais « Redémarrer » ;
        // Windows peut redémarrer de lui-même selon ses propres règles. arret : plugin en cours d'arrêt, tout s'interrompt.
        public static (IssueMiseAJour Store, IssueMiseAJour Windows) MettreAJour(System.Threading.CancellationToken arret)
        {
            var moniteur = Gestes.MoniteurDevant(); // l'écran de l'appui, le même pour les deux moitiés
            var store = System.Threading.Tasks.Task.Run(() => Page(
                "Store", "ms-windows-store://downloadsandupdates", ["Microsoft Store"],
                ["Rechercher les mises à jour", "Obtenir les mises à jour", "Get updates", "Check for updates"],
                ["Tout mettre à jour", "Mettre à jour tout", "Update all"], [], 25,
                ["Mises à jour disponibles", "Updates available", "Tout mettre à jour", "Mettre à jour tout", "Update all"],
                ["Réessayer", "Try again", "erreur", "error", "Something went wrong", "hors connexion", "offline"], moniteur, arret));
            var windows = System.Threading.Tasks.Task.Run(() => Page(
                "Windows Update", "ms-settings:windowsupdate", ["Paramètres", "Settings"],
                ["Rechercher des mises à jour", "Check for updates"],
                ["Télécharger et installer tout", "Tout télécharger et installer", "Installer tout", "Télécharger et installer",
                    "Installer maintenant", "Download & install all", "Install all", "Download & install", "Install now"],
                ["Vous êtes à jour", "You're up to date"], 150, [], [], moniteur, arret));
            System.Threading.Tasks.Task.WaitAll(store, windows);
            return (store.Result, windows.Result);
        }

        // Une page de mises à jour : posée sur sa moitié d'écran, son bouton de recherche cliqué (sauf si l'installation est déjà
        // proposée), puis son bouton d'installation cliqué dès qu'il paraît, et vérifié parti (il disparaît).
        // À jour : un texte « à jour » affiché 8 s après la recherche (Windows Update). Le Store n'en affiche
        // aucun (une recherche vide finit en une seconde, sans trace) : à jour quand, 15 s après la recherche, son bouton
        // de recherche est de nouveau actif (grisé tant qu'elle tourne), sans mise à jour proposée (proposees) ni message
        // d'erreur (erreurs) ; sinon inconnue (relecture de Codex, 25/10). Appli encore suspendue (démarrage à froid lent :
        // ses processus pas encore créés à la première reprise), reprise de nouveau toutes les 2 s tant qu'aucun bouton
        // n'a répondu. Sondage toutes les 0,5 s les 10 premières secondes, puis toutes les 2 s (chaque sondage parcourt la
        // fenêtre).
        internal static IssueMiseAJour Page(String nom, String adresse, String[] titres, String[] rechercher, String[] installer,
            String[] aJour, Int32 attente, String[] proposees, String[] erreurs, IntPtr moniteur, System.Threading.CancellationToken arret)
        {
            var issue = IssueMiseAJour.Inconnue;
            try
            {
                if (!Gestes.Lancer(adresse))
                {
                    return IssueMiseAJour.Echec; // page jamais ouverte : rien à attendre, l'erreur est déjà au journal
                }

                var fenetre = IntPtr.Zero;
                for (var i = 0; i < 40 && fenetre == IntPtr.Zero && !arret.IsCancellationRequested; i++)
                {
                    arret.WaitHandle.WaitOne(500);
                    fenetre = Uia.Fenetres("ApplicationFrameHost").FirstOrDefault(h => titres.Contains(Uia.Titre(h)));
                }

                if (arret.IsCancellationRequested)
                {
                    return IssueMiseAJour.Annulee;
                }

                if (fenetre == IntPtr.Zero)
                {
                    PluginLog.Warning($"mises à jour : fenêtre de {nom} introuvable en 20 s");
                    return IssueMiseAJour.Echec;
                }

                Gestes.Moitie(fenetre, gauche: nom == "Windows Update", moniteur); // Windows Update à gauche, le Store à droite
                var recherchee = false;
                var debut = Environment.TickCount64;
                var reprise = debut + 2000; // prochaine reprise de l'appli si aucun bouton n'a encore répondu
                Int64? recherche = null;
                while (Environment.TickCount64 - debut < attente * 1000L && !arret.IsCancellationRequested)
                {
                    if (Uia.CliquerDans(fenetre, installer))
                    {
                        // Parti : le bouton disparaît (remplacé par la progression) ; encore là au bout de 10 s, inconnue.
                        var parti = Enumerable.Range(0, 20).Any(_ => !arret.WaitHandle.WaitOne(500) && !Uia.Affiche(fenetre, installer));
                        issue = parti ? IssueMiseAJour.Lancee : IssueMiseAJour.Inconnue;
                        break;
                    }

                    if (!recherchee)
                    {
                        recherchee = Uia.CliquerDans(fenetre, rechercher);
                        recherche = recherchee ? Environment.TickCount64 : null;
                        if (!recherchee && Environment.TickCount64 >= reprise)
                        {
                            Paquets.Reprendre(fenetre);
                            reprise = Environment.TickCount64 + 2000;
                        }
                    }
                    else if (recherche is Int64 r && Environment.TickCount64 - r > 8000 && aJour.Length > 0 && Uia.Affiche(fenetre, aJour))
                    {
                        issue = IssueMiseAJour.AJour;
                        break;
                    }
                    else if (recherche is Int64 r2 && Environment.TickCount64 - r2 > 15000 && proposees.Length > 0
                        && Uia.BoutonActif(fenetre, rechercher) && !Uia.Affiche(fenetre, proposees) && !Uia.Affiche(fenetre, erreurs))
                    {
                        issue = IssueMiseAJour.AJour; // Store : recherche finie (bouton actif), rien de proposé, pas d'erreur
                        break;
                    }

                    arret.WaitHandle.WaitOne(Environment.TickCount64 - debut < 10_000 ? 500 : 2000);
                }

                if (arret.IsCancellationRequested)
                {
                    return IssueMiseAJour.Annulee;
                }

                // À jour : rien à suivre, la fenêtre se ferme. Installation lancée ou rien de prouvé : elle reste à l'écran,
                // l'utilisateur y voit la progression ou ce qui bloque. Fermée seulement si, au moment de fermer, elle montre
                // encore sa page de mises à jour à jour (l'utilisateur a pu passer sur une autre page des Paramètres) et que
                // le plugin ne s'arrête pas (relecture de Codex, 25/10).
                if (issue == IssueMiseAJour.AJour && !arret.WaitHandle.WaitOne(1500))
                {
                    var toujours = Uia.BoutonActif(fenetre, rechercher) && (aJour.Length > 0
                        ? Uia.Affiche(fenetre, aJour)
                        : !Uia.Affiche(fenetre, proposees) && !Uia.Affiche(fenetre, erreurs));
                    if (toujours && !arret.IsCancellationRequested) // arrêt pendant ces lectures : rien n'est fermé
                    {
                        Gestes.Fermer(fenetre);
                    }
                    else
                    {
                        PluginLog.Info($"mises à jour : {nom} laissée ouverte (sa page a changé)");
                    }
                }

                if (!recherchee && issue == IssueMiseAJour.Inconnue)
                {
                    issue = IssueMiseAJour.Echec; // ni recherche ni installation : boutons introuvables
                }

                PluginLog.Info($"mises à jour : {nom} → {issue}");
                return issue;
            }
            catch (Exception e)
            {
                PluginLog.Error(e, $"mises à jour : {nom}");
                return IssueMiseAJour.Echec;
            }
        }

        [DllImport("user32.dll")]
        private static extern void keybd_event(Byte bVk, Byte bScan, UInt32 dwFlags, UIntPtr dwExtraInfo);

        [DllImport("kernel32.dll")]
        private static extern Boolean GetSystemTimes(out Int64 repos, out Int64 noyau, out Int64 utilisateur);

        [DllImport("kernel32.dll")]
        private static extern Boolean GlobalMemoryStatusEx(ref MEMORYSTATUSEX etat);

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public UInt32 dwLength;
            public UInt32 dwMemoryLoad;
            public UInt64 ullTotalPhys;
            public UInt64 ullAvailPhys;
            public UInt64 ullTotalPageFile;
            public UInt64 ullAvailPageFile;
            public UInt64 ullTotalVirtual;
            public UInt64 ullAvailVirtual;
            public UInt64 ullAvailExtendedVirtual;
        }

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumerator
        {
        }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            Int32 EnumAudioEndpoints(Int32 flux, Int32 etats, out IntPtr liste);

            [PreserveSig]
            Int32 GetDefaultAudioEndpoint(Int32 flux, Int32 role, out IMMDevice peripherique);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            [PreserveSig]
            Int32 Activate(ref Guid id, Int32 contexte, IntPtr parametres, [MarshalAs(UnmanagedType.IUnknown)] out Object interfaceObtenue);
        }

        [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IAudioEndpointVolume
        {
            [PreserveSig] Int32 RegisterControlChangeNotify(IntPtr rappel);
            [PreserveSig] Int32 UnregisterControlChangeNotify(IntPtr rappel);
            [PreserveSig] Int32 GetChannelCount(out UInt32 canaux);
            [PreserveSig] Int32 SetMasterVolumeLevel(Single niveau, ref Guid contexte);
            [PreserveSig] Int32 SetMasterVolumeLevelScalar(Single niveau, ref Guid contexte);
            [PreserveSig] Int32 GetMasterVolumeLevel(out Single niveau);
            [PreserveSig] Int32 GetMasterVolumeLevelScalar(out Single niveau);
            [PreserveSig] Int32 SetChannelVolumeLevel(UInt32 canal, Single niveau, ref Guid contexte);
            [PreserveSig] Int32 SetChannelVolumeLevelScalar(UInt32 canal, Single niveau, ref Guid contexte);
            [PreserveSig] Int32 GetChannelVolumeLevel(UInt32 canal, out Single niveau);
            [PreserveSig] Int32 GetChannelVolumeLevelScalar(UInt32 canal, out Single niveau);
            [PreserveSig] Int32 SetMute([MarshalAs(UnmanagedType.Bool)] Boolean coupe, ref Guid contexte);
            [PreserveSig] Int32 GetMute([MarshalAs(UnmanagedType.Bool)] out Boolean coupe);
        }

        [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IAudioMeterInformation
        {
            [PreserveSig] Int32 GetPeakValue(out Single crete);
        }
    }
}
