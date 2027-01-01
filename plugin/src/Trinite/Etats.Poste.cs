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
    using System.Threading;

    // Le poste : écran éteint, inactivité de l'utilisateur, appli au premier plan.
    public sealed partial class Observateur
    {
        // Écran éteint par Windows : le pad s'éteint avec lui (aucun réglage Logi ne l'empêche, 24/10) ; rien n'est plus
        // dessiné pour lui. État annoncé par Windows ; à défaut d'abonnement, deviné par l'inactivité. (Deviné seulement,
        // poste verrouillé l'écran s'éteignait après 1 min et non après le délai du mode d'alimentation : le pad, éteint
        // par Logi, était redessiné une minute de plus et restait allumé sur une image figée, mouchard du 29/10.)
        // L'état est lu une seule fois : EcranConnu dit toujours si la réponse rendue vient de Windows.
        private Boolean EcranEteint()
        {
            var etat = EtatAffichage.Etat;
            this.EcranConnu = etat >= 0;
            return this.EcranConnu ? etat == 0 : Inactif() > this.DelaiEcran();
        }

        // La dernière lecture de l'écran vient de Windows, pas de l'inactivité. Au chargement du plugin, Windows n'a pas
        // encore répondu : deviné « allumé » puis annoncé « éteint », l'écran semblait s'éteindre à l'instant et le service
        // Logi était relancé en boucle, toutes les 22 s (27/11).
        public Boolean EcranConnu { get; private set; }

        // Au démarrage du moteur, pas à la première lecture : un plugin arrêté puis rechargé dans le même service se réabonne.
        internal static void SuivreEcran() => EtatAffichage.Demarrer();

        // À l'arrêt du plugin : Windows ne doit plus appeler un code que Logi peut décharger.
        internal static Boolean ArreterEcran() => EtatAffichage.Arreter();

        // Pour l'édition PC Dashboard, qui ne lit rien d'autre ici.
        public Boolean Eteint => this.EcranEteint();

#if !POSTE
        // Appli d'une IA lancée : le processus déjà trouvé vit encore, sinon une recherche par nom (le plus ancien, celui
        // de l'appli, pas d'un onglet), au plus toutes les 3 s quand elle est fermée. Chercher par nom énumère tous les
        // processus : 70 ms chaque seconde pour les trois quand c'était fait à chaque tour.
        // Lancée, ou vue il y a moins de 3 s : un processus d'Antigravity qui se relance ne la fait plus passer « fermée »
        // (tête endormie une seconde, vu le 23/10).
        private Boolean Lancee(Int32 agent)
        {
            if (this.LanceeMaintenant(agent))
            {
                this._vueLancee[agent] = DateTime.UtcNow;
                return true;
            }

            return DateTime.UtcNow - this._vueLancee[agent] < TimeSpan.FromSeconds(3);
        }

        private Boolean LanceeMaintenant(Int32 agent)
        {
            if (this._lancees[agent] is { } connu)
            {
                try
                {
                    if (!connu.HasExited)
                    {
                        return true;
                    }
                }
                catch (Exception)
                {
                    // accès refusé : recherché à nouveau
                }

                connu.Dispose();
                this._lancees[agent] = null;
            }
            else if (DateTime.UtcNow - this._recherche[agent] < TimeSpan.FromSeconds(3))
            {
                return false;
            }

            this._recherche[agent] = DateTime.UtcNow;
            var trouves = Process.GetProcessesByName(Processus[agent]);
            Process? aine = null;
            foreach (var p in trouves)
            {
                try
                {
                    if (!LigneDeCommande.Auxiliaire(p.Id) &&(agent != 0 || AppliClaude(CheminExecutable(p.Id), File.Exists)) && (aine is null || p.StartTime < aine.StartTime))
                    {
                        (aine, var lache) = (p, aine);
                        lache?.Dispose();
                        continue;
                    }
                }
                catch (Exception)
                {
                    // processus sorti entre-temps
                }

                p.Dispose();
            }

            this._lancees[agent] = aine;
            return aine is not null;
        }

        // Un tour meurt avec son appli, sans hook de fin : un travail plus ancien que le lancement actuel (ou appli fermée) est
        // fini. Une demande du relais livrée puis coupée par un redémarrage d'Antigravity montrait « au travail » et l'échange
        // Claude → Antigravity pendant 2 h, sans rien dans l'appli (14/11) ; de même pour Claude et Codex (01/01/2027).
        private DateTime? DemarrageAppli(Int32 agent) => this.LanceeMaintenant(agent) ? Demarrage(this._lancees[agent]) : DateTime.MaxValue;

        internal static DateTime? Demarrage(Process? appli)
        {
            try
            {
                return appli?.StartTime.ToUniversalTime();
            }
            catch (Exception)
            {
                return null; // heure illisible : le hook ou le journal seul fait foi
            }
        }

        // « claude.exe » est aussi le nom du moteur Claude Code (claude-code\<version>\claude.exe, ~\.local\bin\claude.exe),
        // lancé hors de l'appli : maintenance NexusSystem à l'ouverture de session (« claude plugin update »), terminal,
        // autre outil. Pris pour l'appli, il allumait la tête et le quota de Claude au démarrage du PC, appli pas encore
        // lancée (06/11). Une seule règle, celle des lanceurs (Lanceurs.AppliClaude).
        internal static Boolean AppliClaude(String? executable, Func<String, Boolean> existe) => Lanceurs.AppliClaude(executable, existe);

        // Chemin complet de l'exécutable d'un processus, lu par Windows ; null si illisible.
        private static String? CheminExecutable(Int32 pid)
        {
            var processus = OpenProcess(0x1000, false, (UInt32)pid); // PROCESS_QUERY_LIMITED_INFORMATION
            if (processus == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                var tampon = new Char[1024];
                var taille = (UInt32)tampon.Length;
                return QueryFullProcessImageName(processus, 0, tampon, ref taille) ? new String(tampon, 0, (Int32)taille) : null;
            }
            finally
            {
                CloseHandle(processus);
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW")]
        private static extern Boolean QueryFullProcessImageName(IntPtr processus, UInt32 format, [Out] Char[] chemin, ref UInt32 taille);

        [DllImport("kernel32.dll")]
        private static extern IntPtr OpenProcess(UInt32 acces, Boolean herite, UInt32 pid);

        [DllImport("kernel32.dll")]
        private static extern Boolean CloseHandle(IntPtr h);
#endif

        // Temps depuis la dernière touche ou le dernier mouvement de souris de l'utilisateur.
        private static TimeSpan Inactif()
        {
            var info = new LASTINPUTINFO { cbSize = (UInt32)Marshal.SizeOf<LASTINPUTINFO>() };
            return GetLastInputInfo(ref info) ? TimeSpan.FromMilliseconds((UInt32)Environment.TickCount - info.dwTime) : TimeSpan.Zero;
        }

        // Délai d'extinction de l'écran du mode d'alimentation actif (secteur, ou batterie si le PC est sur batterie), lu
        // auprès de Windows ; 0 = jamais. Relu chaque minute : l'utilisateur peut le changer. (La sortie de powercfg, traduite,
        // ne disait pas « secteur » mais « courant alternatif » : le pad prenait 10 min par défaut, écran jamais éteint.)
        private TimeSpan DelaiEcran()
        {
            if (DateTime.UtcNow - this._delaiLu < TimeSpan.FromMinutes(1))
            {
                return this._delaiEcran;
            }

            this._delaiLu = DateTime.UtcNow;
            try
            {
                if (PowerGetActiveScheme(IntPtr.Zero, out var schema) == 0)
                {
                    try
                    {
                        var sousGroupe = SousGroupeVideo;
                        var reglage = ExtinctionVideo;
                        var batterie = GetSystemPowerStatus(out var etat) && etat.ACLineStatus == 0;
                        var lu = batterie
                            ? PowerReadDCValueIndex(IntPtr.Zero, schema, ref sousGroupe, ref reglage, out var secondes)
                            : PowerReadACValueIndex(IntPtr.Zero, schema, ref sousGroupe, ref reglage, out secondes);
                        if (lu == 0)
                        {
                            this._delaiEcran = secondes == 0 ? TimeSpan.MaxValue : TimeSpan.FromSeconds(secondes);
                        }
                    }
                    finally
                    {
                        LocalFree(schema);
                    }
                }
            }
            catch (Exception e)
            {
                PluginLog.Error(e, "délai d'extinction de l'écran");
            }

            return this._delaiEcran;
        }

        // État de l'affichage annoncé par Windows (GUID_CONSOLE_DISPLAY_STATE : 0 éteint, 1 allumé, 2 atténué), dès
        // l'abonnement puis à chaque changement ; atténué compte pour allumé.
        private static class EtatAffichage
        {
            private static readonly Guid Affichage = new("6fe69556-704a-47a0-8f24-c28d936fda47");
            private static readonly RappelAlimentation Rappel = Changement; // gardé en vie pour Windows
            private static volatile Int32 _etat = -1;
            private static IntPtr _abonnement;

            // -1 tant que Windows n'a rien annoncé.
            public static Int32 Etat => _etat;

            public static void Demarrer()
            {
                if (_abonnement != IntPtr.Zero)
                {
                    return;
                }

                try
                {
                    var abonnement = new DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS { Callback = Rappel };
                    var reglage = Affichage;
                    var erreur = PowerSettingRegisterNotification(ref reglage, DEVICE_NOTIFY_CALLBACK, ref abonnement, out _abonnement);
                    if (erreur != 0)
                    {
                        PluginLog.Warning($"état de l'écran : abonnement refusé ({erreur}), deviné par l'inactivité");
                    }
                }
                catch (Exception e)
                {
                    PluginLog.Error(e, "état de l'écran");
                }
            }

            // Vrai si un abonnement a été retiré ; l'état redevient inconnu.
            public static Boolean Arreter()
            {
                var abonnement = Interlocked.Exchange(ref _abonnement, IntPtr.Zero);
                var retire = abonnement != IntPtr.Zero && PowerSettingUnregisterNotification(abonnement) == 0;
                _etat = -1;
                return retire;
            }

            private static UInt32 Changement(IntPtr contexte, UInt32 type, IntPtr reglage)
            {
                // POWERBROADCAST_SETTING : GUID (16 octets), taille des données, puis les données.
                if (type == PBT_POWERSETTINGCHANGE && reglage != IntPtr.Zero && Marshal.ReadInt32(reglage, 16) >= 4)
                {
                    _etat = Marshal.ReadInt32(reglage, 20);
                }

                return 0;
            }

            private const UInt32 DEVICE_NOTIFY_CALLBACK = 2;
            private const UInt32 PBT_POWERSETTINGCHANGE = 0x8013;

            [UnmanagedFunctionPointer(CallingConvention.StdCall)]
            private delegate UInt32 RappelAlimentation(IntPtr contexte, UInt32 type, IntPtr reglage);

            [StructLayout(LayoutKind.Sequential)]
            private struct DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
            {
                public RappelAlimentation Callback;
                public IntPtr Context;
            }

            [DllImport("powrprof.dll")]
            private static extern UInt32 PowerSettingRegisterNotification(ref Guid settingGuid, UInt32 flags, ref DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS recipient, out IntPtr registrationHandle);

            [DllImport("powrprof.dll")]
            private static extern UInt32 PowerSettingUnregisterNotification(IntPtr registrationHandle);
        }

        private static readonly Guid SousGroupeVideo = new("7516b95f-f776-4464-8c53-06167f40cc99"); // GUID_VIDEO_SUBGROUP
        private static readonly Guid ExtinctionVideo = new("3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e"); // GUID_VIDEO_POWERDOWN_TIMEOUT

        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_POWER_STATUS
        {
            public Byte ACLineStatus;
            public Byte BatteryFlag;
            public Byte BatteryLifePercent;
            public Byte SystemStatusFlag;
            public UInt32 BatteryLifeTime;
            public UInt32 BatteryFullLifeTime;
        }

        [DllImport("powrprof.dll")]
        private static extern UInt32 PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

        [DllImport("powrprof.dll")]
        private static extern UInt32 PowerReadACValueIndex(IntPtr rootPowerKey, IntPtr schemeGuid, ref Guid subGroupOfPowerSettingsGuid, ref Guid powerSettingGuid, out UInt32 acValueIndex);

        [DllImport("powrprof.dll")]
        private static extern UInt32 PowerReadDCValueIndex(IntPtr rootPowerKey, IntPtr schemeGuid, ref Guid subGroupOfPowerSettingsGuid, ref Guid powerSettingGuid, out UInt32 dcValueIndex);

        [DllImport("kernel32.dll")]
        private static extern Boolean GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr mem);

        public static String PremierPlan() => PremierPlan(GetForegroundWindow());

        // Processus d'une fenêtre donnée ("" si inconnue).
        public static String PremierPlan(IntPtr fenetre)
        {
            try
            {
                _ = GetWindowThreadProcessId(fenetre, out var pid);
                return pid == 0 ? "" : Process.GetProcessById((Int32)pid).ProcessName;
            }
            catch (Exception)
            {
                return "";
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LASTINPUTINFO
        {
            public UInt32 cbSize;
            public UInt32 dwTime;
        }

        [DllImport("user32.dll")]
        private static extern Boolean GetLastInputInfo(ref LASTINPUTINFO plii);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern UInt32 GetWindowThreadProcessId(IntPtr hWnd, out UInt32 processId);
    }
}
