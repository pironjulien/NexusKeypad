// Le plugin, comme le service Logi qui le charge, ne tourne que sous Windows (UI Automation, user32, COM).
[assembly: System.Runtime.Versioning.SupportedOSPlatform("windows")]

namespace Loupedeck.TrinitePlugin
{
    using System;
    using System.Diagnostics;
    using System.Globalization;
    using System.Linq;
    using System.Runtime.InteropServices;
    using System.Text.RegularExpressions;

    // Fenêtre de Claude (appli de bureau sans port de débogage) par UI Automation : champ « Prompt », bouton de dictée,
    // bouton « Utilisation » (quota de la semaine) de sa barre d'état.
    public static class Uia
    {
        private const Int32 TreeScopeDescendants = 4;
        private const Int32 NomPropriete = 30005; // UIA_NamePropertyId
        private const Int32 TypePropriete = 30003; // UIA_ControlTypePropertyId
        private const Int32 ActifPropriete = 30010; // UIA_IsEnabledPropertyId
        private const Int32 ValeurPropriete = 30045; // UIA_ValueValuePropertyId
        private const Int32 FocusClavier = 30008; // UIA_HasKeyboardFocusPropertyId
        private const Int32 HorsEcran = 30022; // UIA_IsOffscreenPropertyId
        private const Int32 TypeEdit = 50004; // UIA_EditControlTypeId
        private const Int32 TypeBouton = 50000; // UIA_ButtonControlTypeId
        private const Int32 TypeDocument = 50030; // UIA_DocumentControlTypeId
        private const Int32 MotifInvoke = 10000;
        private const Int32 MotifToggle = 10015;
        private const Int32 MotifDefilement = 10004; // UIA_ScrollPatternId
        private const Int32 MotifDeplier = 10005; // UIA_ExpandCollapsePatternId
        private const Int32 Rectangle = 30001; // UIA_BoundingRectanglePropertyId : gauche, haut, largeur, hauteur
        private const Int32 DefilementPossible = 30034; // UIA_IsScrollPatternAvailablePropertyId
        private const Int32 DefilementVertical = 30058; // UIA_ScrollVerticallyScrollablePropertyId (30057 : horizontal)
        private const Int32 SousChaine = 2; // PropertyConditionFlags_MatchSubstring

#if !POSTE
        // Libellés de Claude, en français et en anglais (ses fichiers de langue fr-FR et en-US, ion-dist/i18n) : l'appli
        // suit la langue de Windows.
        private static readonly String[] ArretDictee = ["Arrêter la dictée", "Stop dictation"];
        private static readonly String[] Micro = ["Maintenez appuyé pour enregistrer", "Press and hold to record"];
        private static readonly String[] Utilisation = ["Utilisation :", "Usage:"]; // début du nom : « Utilisation : <quotas> »
        private static readonly String[] Renommer = [", renommer la session", ", rename session"]; // « <titre>, renommer la session »
#endif

        // Bouton dont le nom est l'un de ces libellés (exact, ou contenu si sousChaine) : un seul parcours de l'arbre.
        private static IUIAutomationCondition Bouton(IUIAutomation uia, String[] noms, Boolean sousChaine = false) =>
            uia.CreateAndCondition(uia.CreatePropertyCondition(TypePropriete, TypeBouton), noms
                .Select(n => sousChaine ? uia.CreatePropertyConditionEx(NomPropriete, n, SousChaine) : uia.CreatePropertyCondition(NomPropriete, n))
                .Aggregate(uia.CreateOrCondition));

        private static IUIAutomation Nouveau() =>
            Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("ff48dba4-60ef-4201-aa87-54103eef594e"))
                ?? throw new InvalidOperationException("UI Automation est absent de Windows.")) as IUIAutomation
                ?? throw new InvalidOperationException("UI Automation ne répond pas.");

#if !POSTE
        // Donne le focus au champ de la fenêtre de Claude ; renvoie null si c'est prêt, sinon la raison.
        // vide : refusé si l'utilisateur a déjà commencé à écrire ; sinon le texte s'ajoute au sien (Photo, Capture).
        public static String? PreparerSaisieClaude(IntPtr fenetre, Boolean vide) => PreparerSaisie(fenetre, vide, TypeEdit, "Prompt", "Claude");

        // Même préparation pour Antigravity : son champ « Message input » (une liste déroulante pour UI Automation, à cause
        // de ses suggestions @ et /), sans son port de débogage.
        public static String? PreparerSaisieAntigravity(IntPtr fenetre, Boolean vide) => PreparerSaisie(fenetre, vide, TypeListeDeroulante, "Message input", "Antigravity");

        private const Int32 TypeListeDeroulante = 50003; // UIA_ComboBoxControlTypeId

        private static String? PreparerSaisie(IntPtr fenetre, Boolean vide, Int32 type, String nom, String appli)
        {
            var uia = Nouveau();
            var champs = uia.ElementFromHandle(fenetre)?.FindAll(TreeScopeDescendants,
                uia.CreateAndCondition(uia.CreatePropertyCondition(TypePropriete, type), uia.CreatePropertyCondition(NomPropriete, nom)));
            if (champs is null || champs.Length != 1)
            {
                return champs is null || champs.Length == 0 ? $"champ de saisie de {appli} introuvable" : $"plusieurs champs de saisie dans {appli}";
            }

            if (champs.GetElement(0) is not { } champ)
            {
                return $"champ de saisie de {appli} introuvable";
            }

            if (vide)
            {
                if (champ.GetCurrentPropertyValue(ValeurPropriete) is not String texte)
                {
                    return $"contenu du champ de {appli} illisible";
                }

                if (texte.Trim().Length > 0)
                {
                    return $"le champ de {appli} contient déjà un brouillon";
                }
            }

            champ.SetFocus();
            for (var i = 0; i < 6; i++) // Chromium l'annonce un instant après
            {
                if (champ.GetCurrentPropertyValue(FocusClavier) is true)
                {
                    return null;
                }

                System.Threading.Thread.Sleep(50);
            }

            return $"le champ de {appli} n'a pas pris le focus";
        }
#endif

        // Clic natif (UI Automation, comme le lecteur d'écran) sur le premier bouton visible au nom donné, dans les
        // fenêtres d'un processus ; vrai s'il a été cliqué. Antigravity n'ouvre son micro que sur un clic de ce genre
        // (un element.click() ou un clic simulé par son port de débogage restent sans effet, 23/10).
        public static Boolean Cliquer(String processus, params String[] noms) => Fenetres(processus).Any(f => CliquerDans(f, noms));

        // Titres de tous les onglets de Chrome (barre d'onglets, publiée même fenêtre derrière), actifs ou non.
        public static System.Collections.Generic.List<String> OngletsChrome()
        {
            var uia = Nouveau();
            var noms = new System.Collections.Generic.List<String>();
            foreach (var fenetre in Fenetres("chrome"))
            {
                var onglets = uia.ElementFromHandle(fenetre)?.FindAll(TreeScopeDescendants, uia.CreatePropertyCondition(TypePropriete, 50019)); // TabItem
                for (var i = 0; i < (onglets?.Length ?? 0); i++)
                {
                    if (onglets?.GetElement(i)?.GetCurrentPropertyValue(NomPropriete) is String nom)
                    {
                        noms.Add(nom);
                    }
                }
            }

            return noms;
        }

        // Un élément de la fenêtre dont le nom contient un de ces textes (« Vous êtes à jour »…), rien n'est cliqué.
        public static Boolean Affiche(IntPtr fenetre, params String[] textes)
        {
            var uia = Nouveau();
            var racine = uia.ElementFromHandle(fenetre);
            return textes.Any(t => racine?.FindFirst(TreeScopeDescendants, uia.CreatePropertyConditionEx(NomPropriete, t, SousChaine)) is not null);
        }

        // Même clic, dans une seule fenêtre (le Store, derrière : Invoke n'a pas besoin du premier plan).
        public static Boolean CliquerDans(IntPtr fenetre, params String[] noms)
        {
            var uia = Nouveau();
            var racine = uia.ElementFromHandle(fenetre);
            // Seulement un bouton actif : grisé (Windows Update pendant sa recherche), Invoke lève UIA_E_ELEMENTNOTENABLED.
            var actif = uia.CreatePropertyCondition(ActifPropriete, true);
            foreach (var nom in noms)
            {
                var bouton = racine?.FindFirst(TreeScopeDescendants, uia.CreateAndCondition(actif,
                    uia.CreateAndCondition(uia.CreatePropertyCondition(TypePropriete, TypeBouton), uia.CreatePropertyCondition(NomPropriete, nom))));
                if (bouton?.GetCurrentPattern(MotifInvoke) is IUIAutomationInvokePattern appui)
                {
                    try
                    {
                        appui.Invoke();
                        return true;
                    }
                    catch (COMException e) when ((UInt32)e.HResult is 0x80040200 or 0x80040201) // grisé ou disparu entre-temps
                    {
                        return false;
                    }
                }
            }

            return false;
        }

        // Un de ces boutons est affiché et actif (pas grisé).
        public static Boolean BoutonActif(IntPtr fenetre, params String[] noms)
        {
            var uia = Nouveau();
            var racine = uia.ElementFromHandle(fenetre);
            var actif = uia.CreateAndCondition(uia.CreatePropertyCondition(ActifPropriete, true), uia.CreatePropertyCondition(TypePropriete, TypeBouton));
            return noms.Any(nom => racine?.FindFirst(TreeScopeDescendants, uia.CreateAndCondition(actif, uia.CreatePropertyCondition(NomPropriete, nom))) is not null);
        }

        // Titre d'une fenêtre (vide si elle n'en a pas).
        public static String Titre(IntPtr h)
        {
            var texte = new Char[GetWindowTextLength(h) + 1];
            var longueur = GetWindowText(h, texte, texte.Length);
            return longueur > 0 ? new String(texte, 0, longueur) : "";
        }

        // Fenêtres visibles d'un processus (toutes, pas seulement « MainWindowHandle » : chez Antigravity, c'est une fenêtre
        // vide, sans titre ni boutons, 23/10).
        // Sa fenêtre principale : la plus grande fenêtre visible titrée (pas une bulle, comme celle du chat vocal de Codex).
        public static IntPtr FenetrePrincipale(String processus) =>
            Fenetres(processus).OrderByDescending(h => GetWindowRect(h, out var r) ? (Int64)(r.Droite - r.Gauche) * (r.Bas - r.Haut) : 0).FirstOrDefault();

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public Int32 Gauche, Haut, Droite, Bas;
        }

        [DllImport("user32.dll")]
        private static extern Boolean GetWindowRect(IntPtr h, out RECT r);

        // Fenêtre visible d'un processus au titre exact (une appli web installée : « Codex LB » dans chrome) ; zéro si aucune.
        public static IntPtr FenetreTitree(String processus, String titre) => Fenetres(processus).FirstOrDefault(h => Titre(h) == titre);

        // Fenêtre dont le titre commence par ce texte (Codex LB : « Codex LB - 127.0.0.1 » depuis le 25/10).
        public static IntPtr FenetreTitreDebut(String processus, String debut) =>
            Fenetres(processus).FirstOrDefault(h => Titre(h).StartsWith(debut, StringComparison.Ordinal));

        // Adresse de la page d'une fenêtre de Chrome : la valeur de son document (UI Automation) ; null si illisible.
        public static String? AdresseDocument(IntPtr fenetre)
        {
            try
            {
                var uia = Nouveau();
                return uia.ElementFromHandle(fenetre)?.FindFirst(TreeScopeDescendants, uia.CreatePropertyCondition(TypePropriete, TypeDocument))
                    ?.GetCurrentPropertyValue(ValeurPropriete) as String;
            }
            catch (Exception)
            {
                return null; // fenêtre fermée entre-temps
            }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern Int32 GetWindowText(IntPtr h, [Out] Char[] texte, Int32 max);

        public static System.Collections.Generic.List<IntPtr> Fenetres(String processus)
        {
            var pids = Process.GetProcessesByName(processus).Select(p => (UInt32)p.Id).ToHashSet();
            var fenetres = new System.Collections.Generic.List<IntPtr>();
            EnumWindows((h, _) =>
            {
                if (GetWindowThreadProcessId(h, out var pid) != 0 && pids.Contains(pid) && IsWindowVisible(h) && GetWindowTextLength(h) > 0)
                {
                    fenetres.Add(h);
                }

                return true;
            }, IntPtr.Zero);
            return fenetres;
        }

        private delegate Boolean RappelFenetre(IntPtr h, IntPtr l);

        [DllImport("user32.dll")]
        private static extern Boolean EnumWindows(RappelFenetre rappel, IntPtr l);

        [DllImport("user32.dll")]
        private static extern Boolean IsWindowVisible(IntPtr h);

        [DllImport("user32.dll")]
        private static extern UInt32 GetWindowThreadProcessId(IntPtr hWnd, out UInt32 processId);

        [DllImport("user32.dll")]
        private static extern Int32 GetWindowTextLength(IntPtr h);

#if !POSTE
        // Claude expose l'ID de sa session dans la valeur du document WebView. Le titre n'est qu'un affichage :
        // plusieurs conversations peuvent avoir le même nom. Une adresse absente, étrangère ou ambiguë ne prouve rien.
        public static String? SessionClaudeDepuisAdresses(System.Collections.Generic.IEnumerable<String> adresses)
        {
            var ids = adresses.Where(a => Uri.TryCreate(a, UriKind.Absolute, out var u)
                    && u.Scheme == Uri.UriSchemeHttps && u.Host.Equals("claude.ai", StringComparison.OrdinalIgnoreCase)
                    && u.IsDefaultPort && String.IsNullOrEmpty(u.UserInfo))
                .Select(a => new Uri(a).AbsolutePath)
                .Select(p => Regex.Match(p, @"^/epitaxy/local_([0-9a-fA-F-]{36})/?$"))
                .Where(m => m.Success && Guid.TryParseExact(m.Groups[1].Value, "D", out _))
                .Select(m => "local_" + Guid.Parse(m.Groups[1].Value).ToString("D"))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            return ids.Length == 1 ? ids[0] : null;
        }

        public static String? SessionClaudeAffichee()
        {
            try { return SessionClaudeFenetre(FenetrePrincipale("claude")); }
            catch (Exception) { return null; }
        }

        private static String? SessionClaudeFenetre(IntPtr fenetre)
        {
            try
            {
                if (fenetre == IntPtr.Zero) { return null; }
                var uia = Nouveau();
                var documents = uia.ElementFromHandle(fenetre)?.FindAll(TreeScopeDescendants,
                    uia.CreatePropertyCondition(TypePropriete, TypeDocument));
                var adresses = new System.Collections.Generic.List<String>();
                for (var i = 0; i < (documents?.Length ?? 0); i++)
                {
                    if (documents?.GetElement(i) is not { } document)
                    {
                        continue;
                    }

                    if (document.GetCurrentPropertyValue(HorsEcran) is false
                        && document.GetCurrentPropertyValue(ValeurPropriete) is String adresse) { adresses.Add(adresse); }
                }
                return SessionClaudeDepuisAdresses(adresses);
            }
            catch (Exception) { return null; }
        }

        // Titre de la conversation affichée dans Claude : son en-tête « <titre>, renommer la session » ; null si illisible.
        public static String? TitreClaudeAffiche()
        {
            var uia = Nouveau();
            foreach (var fenetre in Fenetres("claude"))
            {
                var bouton = uia.ElementFromHandle(fenetre)?.FindFirst(TreeScopeDescendants, Bouton(uia, Renommer, sousChaine: true));
                if (bouton?.GetCurrentPropertyValue(NomPropriete) is String nom && Renommer.FirstOrDefault(s => nom.EndsWith(s, StringComparison.Ordinal)) is String suffixe)
                {
                    return nom[..^suffixe.Length];
                }
            }

            return null;
        }

        // Une dictée de Claude est en cours : son bouton « Arrêter la dictée » est là (rien n'est cliqué).
        public static Boolean DicteeClaude() => DicteeClaudeObservee() == true;

        // Sans fenêtre ou sans commande micro lisible, l'absence du bouton d'arrêt ne prouve pas un micro arrêté.
        public static Boolean? DicteeClaudeObservee()
        {
            try
            {
                var uia = Nouveau();
                var fenetres = Fenetres("claude");
                if (fenetres.Count == 0) { return null; }
                var inconnue = false;
                foreach (var fenetre in fenetres)
                {
                    var racine = uia.ElementFromHandle(fenetre);
                    if (racine?.FindFirst(TreeScopeDescendants, Bouton(uia, ArretDictee)) is not null) { return true; }
                    if (racine?.FindFirst(TreeScopeDescendants, Bouton(uia, Micro)) is null) { inconnue = true; }
                }
                return inconnue ? null : false;
            }
            catch (Exception) { return null; }
        }

        // Arrête une dictée de Claude en cours, dans n'importe laquelle de ses fenêtres ; vrai s'il y en avait une.
        public static Boolean ArreterDicteeClaude()
        {
            foreach (var fenetre in Fenetres("claude"))
            {
                var uia = Nouveau();
                var bouton = uia.ElementFromHandle(fenetre)?.FindFirst(TreeScopeDescendants, Bouton(uia, ArretDictee));
                if (bouton?.GetCurrentPattern(MotifInvoke) is IUIAutomationInvokePattern appui)
                {
                    appui.Invoke();
                    return true;
                }

                if (bouton?.GetCurrentPattern(MotifToggle) is IUIAutomationTogglePattern bascule)
                {
                    bascule.Toggle();
                    return true;
                }
            }

            return false;
        }

        // Lance la dictée de Claude (l'arrêt passe par ArreterDicteeClaude, avant) : son micro « Maintenez appuyé pour
        // enregistrer », basculé comme un clic, attendu 2 s au plus s'il n'est pas encore là (vue qui change).
        public static String? DicterClaude(IntPtr fenetre)
        {
            var uia = Nouveau();
            IUIAutomationElement? micro = null;
            for (var i = 0; i < 7 && (micro = uia.ElementFromHandle(fenetre)?.FindFirst(TreeScopeDescendants, Bouton(uia, Micro))) is null; i++)
            {
                System.Threading.Thread.Sleep(300);
            }

            if (micro is null)
            {
                return "bouton de dictée de Claude introuvable";
            }

            // Préférer le clic du bouton Chromium à son motif Toggle également exposé. La conséquence reste
            // vérifiée par l'appelant, sans second clic de secours lorsqu'elle est inconnue.
            if (micro.GetCurrentPattern(MotifInvoke) is IUIAutomationInvokePattern appui)
            {
                appui.Invoke();
            }
            else if (micro.GetCurrentPattern(MotifToggle) is IUIAutomationTogglePattern bascule)
            {
                bascule.Toggle();
            }
            else
            {
                return "bouton de dictée de Claude inactif";
            }

            return null;
        }

        // Conversation de Claude descendue jusqu'au dernier message. D'abord son propre bouton « Défiler vers le bas » : le
        // fil ne garde qu'une partie de la conversation (« Charger les messages suivants »), et le mettre à 100 % ne menait
        // qu'à la fin de ce morceau, au milieu de la conversation, et faisait remonter la vue après le bouton (25/10). Le
        // bouton seul : il charge la vraie fin ; sans lui, la conversation est déjà en bas. Vrai s'il a été pressé.
        // autorise : revérifié avec la fenêtre visée juste avant le défilement ; faux, rien ne défile.
        private static readonly String[] BasClaude = ["Défiler vers le bas", "Scroll to bottom"];

        public static Boolean DescendreClaude(Func<IntPtr, Boolean> autorise)
        {
            var uia = Nouveau();
            foreach (var fenetre in Fenetres("claude"))
            {
                var bas = BasClaude.Select(nom => uia.ElementFromHandle(fenetre)?.FindFirst(TreeScopeDescendants,
                        uia.CreateAndCondition(uia.CreatePropertyCondition(TypePropriete, TypeBouton), uia.CreatePropertyCondition(NomPropriete, nom))))
                    .FirstOrDefault(b => b is not null);
                if (bas?.GetCurrentPattern(MotifInvoke) is IUIAutomationInvokePattern appui)
                {
                    if (!autorise(fenetre))
                    {
                        return false;
                    }

                    try
                    {
                        appui.Invoke();
                        return true;
                    }
                    catch (COMException)
                    {
                        // disparu entre-temps (déjà en bas) : le défilement ci-dessous suffit
                    }
                }

            }

            return false;
        }

        // Le bouton « Utilisation » de la barre d'état de Claude est là (rien n'est cliqué).
        public static Boolean BoutonUtilisationClaude() => BoutonsUtilisation().Any(b => b is not null);

        private static System.Collections.Generic.IEnumerable<IUIAutomationElement?> BoutonsUtilisation()
        {
            var uia = Nouveau();
            return Fenetres("claude").Select(fenetre => uia.ElementFromHandle(fenetre)?.FindFirst(TreeScopeDescendants, Bouton(uia, Utilisation, sousChaine: true)));
        }

        // État relu, sans geste. Null distingue une lecture impossible d'une boîte réellement refermée.
        public static Boolean? UtilisationClaudeOuverte()
        {
            try
            {
                var etats = BoutonsUtilisation().OfType<IUIAutomationElement>().Select(b =>
                    b.GetCurrentPattern(MotifDeplier) is IUIAutomationExpandCollapsePattern menu
                        ? menu.CurrentExpandCollapseState : -1).ToArray();
                return etats.Length == 1 && etats[0] is 0 or 1 ? etats[0] == 1 : null;
            }
            catch (Exception) { return null; }
        }

        // Relire une conséquence jusqu'à son échéance. Une lecture en échec reste inconnue, jamais « fermé ».
        // Horloge et pause injectables pour les scénarios de délai/erreur hors du poste, sans simuler une preuve native.
        public static Boolean ConfirmerEtat(Func<Boolean?> lire, Boolean voulu, Int32 delaiMs = 1618,
            Action<Int32>? pause = null, Func<Int64>? horloge = null)
        {
            pause ??= System.Threading.Thread.Sleep;
            horloge ??= () => Environment.TickCount64;
            var fin = horloge() + delaiMs;
            do
            {
                try { if (lire() is Boolean etat && etat == voulu) { return true; } }
                catch (Exception) { }
                if (horloge() >= fin) { return false; }
                pause(100);
            } while (true);
        }

        // Le geste part une fois ; ni lecture lente, ni erreur après son envoi ne provoque de second clic.
        public static Boolean GestePuisEtat(Action geste, Func<Boolean?> lire, Boolean voulu, Int32 delaiMs = 1618,
            Action<Int32>? pause = null, Func<Int64>? horloge = null)
        {
            try { geste(); }
            catch (Exception) { return false; }
            return ConfirmerEtat(lire, voulu, delaiMs, pause, horloge);
        }

        // Referme la boîte « Utilisation » de Claude si elle est dépliée ; vrai seulement après relecture de sa fermeture.
        public static Boolean FermerUtilisationClaude()
        {
            foreach (var bouton in BoutonsUtilisation())
            {
                if (bouton?.GetCurrentPattern(MotifDeplier) is IUIAutomationExpandCollapsePattern menu
                    && menu.CurrentExpandCollapseState == 1)
                {
                    // Le bouton Chromium est un basculeur. Son Collapse peut ne rien faire malgré le motif exposé.
                    if (bouton.GetCurrentPattern(MotifInvoke) is IUIAutomationInvokePattern appui)
                    {
                        return GestePuisEtat(appui.Invoke, UtilisationClaudeOuverte, false);
                    }
                    return GestePuisEtat(menu.Collapse, UtilisationClaudeOuverte, false);
                }
            }

            return false;
        }

        // Ouvre le menu « Utilisation » de la barre d'état de Claude (quotas en détail), à la demande de l'utilisateur.
        public static Boolean OuvrirUtilisationClaude()
        {
            foreach (var bouton in BoutonsUtilisation())
            {
                if (bouton?.GetCurrentPattern(MotifDeplier) is IUIAutomationExpandCollapsePattern ouvert && ouvert.CurrentExpandCollapseState == 1)
                {
                    return true;
                }
                if (bouton?.GetCurrentPattern(MotifInvoke) is IUIAutomationInvokePattern appui)
                {
                    return GestePuisEtat(appui.Invoke, UtilisationClaudeOuverte, true);
                }
                if (bouton?.GetCurrentPattern(MotifDeplier) is IUIAutomationExpandCollapsePattern menu)
                {
                    if (menu.CurrentExpandCollapseState == 1) { return true; }
                    return GestePuisEtat(menu.Expand, UtilisationClaudeOuverte, true);
                }

            }

            return false;
        }

        // Une mesure courante n'appartient à une session que si son identité est relue avant ET après elle. Le lecteur
        // natif ci-dessous capture un seul HWND : une autre fenêtre ou un changement de compte/session reste inconnu.
        public static Quota? QuotaClaudeVerifiee(String? sessionAttendue, Func<String?> sessionCourante, Func<Quota?> lire)
        {
            try
            {
                if (String.IsNullOrWhiteSpace(sessionAttendue)
                    || !String.Equals(sessionCourante(), sessionAttendue, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                var quota = lire();
                return quota is not null && String.Equals(sessionCourante(), sessionAttendue, StringComparison.OrdinalIgnoreCase) ? quota : null;
            }
            catch (Exception) { return null; }
        }

        // Secours courant, sans ouvrir le menu. La mesure reste partielle, mais aucune fenêtre ni jauge d'une autre
        // session ne peut être empruntée. Le sessionId attendu provient du relevé de l'organisation côté Observateur.
        public static Quota? QuotaClaude(String? sessionAttendue)
        {
            try
            {
                var fenetre = FenetrePrincipale("claude");
                if (fenetre == IntPtr.Zero) { return null; }
                return QuotaClaudeVerifiee(sessionAttendue, () => SessionClaudeFenetre(fenetre), () =>
                {
                    var uia = Nouveau();
                    var boutons = uia.ElementFromHandle(fenetre)?.FindAll(TreeScopeDescendants,
                        uia.CreateAndCondition(Bouton(uia, Utilisation, sousChaine: true), uia.CreatePropertyCondition(HorsEcran, false)));
                    if (boutons?.Length != 1 || boutons.GetElement(0)?.GetCurrentPropertyValue(NomPropriete) is not String nom
                        || Regex.Match(nom, @"(\d+(?:[.,]\d+)?)\s*%") is not { Success: true } part) { return null; }
                    var valeur = Double.Parse(part.Groups[1].Value.Replace(',', '.'), CultureInfo.InvariantCulture) / 100;
                    var estCinq = nom.Contains("session", StringComparison.OrdinalIgnoreCase)
                        || nom.Contains("5 h", StringComparison.OrdinalIgnoreCase)
                        || nom.Contains("5-h", StringComparison.OrdinalIgnoreCase)
                        || nom.Contains("cinq", StringComparison.OrdinalIgnoreCase)
                        || nom.Contains("5 hour", StringComparison.OrdinalIgnoreCase)
                        || nom.Contains("5 heure", StringComparison.OrdinalIgnoreCase);
                    return estCinq ? new(valeur, null) : new(null, valeur);
                });
            }
            catch (Exception) { return null; }
        }

        // Antigravity sans son port de débogage (comme Relay, ses interfaces prévues seulement) : sa page telle qu'il la
        // publie à UI Automation, comme pour un lecteur d'écran (relevé sur Antigravity 2.40, 14/12). La vue affichée est
        // l'adresse de son document (http://127.0.0.1:<port>/c/<id>), chaque ligne de la barre latérale un lien vers
        // cette adresse, le sélecteur de modèle un bouton « Select model, current: <modèle> ».
        private const Int32 TypeLien = 50005; // UIA_HyperlinkControlTypeId
        private const String ProcessusAgy = "Antigravity";
        private const String ModeleAgy = "Select model, current: ";
        private static readonly Regex RouteAgy = new(@"^http://(?:127\.0\.0\.1|localhost|\[::1\]):[0-9]{1,5}/c/([0-9a-fA-F-]{36})(?:[/?#]|$)");

        // Identifiant d'une adresse de vue d'Antigravity ; null pour toute autre page.
        public static String? ConversationDeRoute(String? adresse) => RouteAgy.Match(adresse ?? "") is { Success: true } m
            && Guid.TryParseExact(m.Groups[1].Value, "D", out var id) ? id.ToString("D") : null;

        // La conversation affichée : une seule adresse de vue parmi les documents de ses fenêtres ; sinon null.
        public static String? ConversationAntigravityAffichee()
        {
            try
            {
                var uia = Nouveau();
                var ids = Fenetres(ProcessusAgy).SelectMany(f => Tous(uia, f, uia.CreatePropertyCondition(TypePropriete, TypeDocument)))
                    .Select(d => ConversationDeRoute(d.GetCurrentPropertyValue(ValeurPropriete) as String)).OfType<String>()
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                return ids.Length == 1 ? ids[0] : null;
            }
            catch (Exception) { return null; }
        }

        // Le lien de sa ligne dans la barre latérale (barre repliée ou conversation hors de la liste : absent).
        private static IUIAutomationElement? LienAntigravity(IUIAutomation uia, String id) => Fenetres(ProcessusAgy)
            .SelectMany(f => Tous(uia, f, uia.CreatePropertyCondition(TypePropriete, TypeLien)))
            .FirstOrDefault(l => String.Equals(ConversationDeRoute(l.GetCurrentPropertyValue(ValeurPropriete) as String), id, StringComparison.OrdinalIgnoreCase));

        // « open » (affichée), « ready » (sa ligne est là, un appui peut l'ouvrir), sinon null : l'état que
        // NavigationAntigravity attend avant son geste unique.
        public static String? NavigationAntigravity(String id)
        {
            try
            {
                if (String.Equals(ConversationAntigravityAffichee(), id, StringComparison.OrdinalIgnoreCase)) { return "open"; }
                return LienAntigravity(Nouveau(), id) is not null ? "ready" : null;
            }
            catch (Exception) { return null; }
        }

        // Appui natif (Invoke) sur sa ligne : sans souris ni premier plan.
        public static Boolean OuvrirAntigravity(String id)
        {
            try
            {
                if (LienAntigravity(Nouveau(), id)?.GetCurrentPattern(MotifInvoke) is not IUIAutomationInvokePattern appui) { return false; }
                appui.Invoke();
                return true;
            }
            catch (Exception) { return false; }
        }

        private static IUIAutomationElement? SelecteurModeleAntigravity(IUIAutomation uia) => Fenetres(ProcessusAgy)
            .Select(f => uia.ElementFromHandle(f)?.FindFirst(TreeScopeDescendants,
                uia.CreateAndCondition(uia.CreatePropertyCondition(TypePropriete, TypeBouton), uia.CreatePropertyConditionEx(NomPropriete, ModeleAgy, SousChaine))))
            .FirstOrDefault(b => b is not null);

        // Nom du modèle choisi (« Gemini 4 Hydrogen Medium ») ; null si illisible.
        public static String? ModeleAntigravity()
        {
            try
            {
                return SelecteurModeleAntigravity(Nouveau())?.GetCurrentPropertyValue(NomPropriete) is String nom
                    && nom.StartsWith(ModeleAgy, StringComparison.Ordinal) ? nom[ModeleAgy.Length..].Trim() : null;
            }
            catch (Exception) { return null; }
        }

        // Menu des modèles (ses quotas, « View Usage ») : ouvert (vrai), fermé (faux), illisible (null).
        public static Boolean? MenuModelesAntigravityOuvert()
        {
            try
            {
                return SelecteurModeleAntigravity(Nouveau())?.GetCurrentPattern(MotifDeplier) is IUIAutomationExpandCollapsePattern menu
                    && menu.CurrentExpandCollapseState is 0 or 1 ? menu.CurrentExpandCollapseState == 1 : null;
            }
            catch (Exception) { return null; }
        }

        // Ouvre ou referme le menu des modèles, puis relit son état ; vrai s'il est dans l'état voulu.
        public static Boolean MenuModelesAntigravity(Boolean ouvrir)
        {
            try
            {
                var bouton = SelecteurModeleAntigravity(Nouveau());
                if (bouton?.GetCurrentPattern(MotifDeplier) is not IUIAutomationExpandCollapsePattern menu) { return false; }
                if (menu.CurrentExpandCollapseState == 1 == ouvrir) { return true; }
                return GestePuisEtat(ouvrir ? menu.Expand : menu.Collapse, MenuModelesAntigravityOuvert, ouvrir);
            }
            catch (Exception) { return false; }
        }

        // Détail des quotas : menu des modèles ouvert, puis son sous-menu « View Usage », laissé ouvert pour l'utilisateur.
        // Chromium expose le motif Expand de l'entrée sans l'exécuter (relevé sur Antigravity 2.40, 14/12) : l'entrée a
        // alors le focus clavier et flecheDroite, la flèche droite d'un humain dans un menu, l'ouvre (appli devant).
        // Vrai si le sous-menu est relu ouvert.
        public static Boolean UsageAntigravity(Func<Boolean> flecheDroite)
        {
            try
            {
                if (!MenuModelesAntigravity(ouvrir: true)) { return false; }
                var uia = Nouveau();
                var condition = uia.CreateAndCondition(uia.CreatePropertyCondition(TypePropriete, 50011), // UIA_MenuItemControlTypeId
                    uia.CreatePropertyCondition(NomPropriete, "View Usage"));
                IUIAutomationElement? Entree() => Fenetres(ProcessusAgy).Select(f => uia.ElementFromHandle(f)?.FindFirst(TreeScopeDescendants, condition))
                    .FirstOrDefault(e => e is not null);
                Boolean? Ouvert() => Entree()?.GetCurrentPattern(MotifDeplier) is IUIAutomationExpandCollapsePattern sous
                    && sous.CurrentExpandCollapseState is 0 or 1 ? sous.CurrentExpandCollapseState == 1 : null;
                if (!ConfirmerEtat(() => Entree() is not null, true, 2000)) { return false; }
                if (Entree() is not { } entree || entree.GetCurrentPattern(MotifDeplier) is not IUIAutomationExpandCollapsePattern motif) { return false; }
                if (GestePuisEtat(motif.Expand, Ouvert, true, 600)) { return true; }
                entree.SetFocus();
                return ConfirmerEtat(() => Entree()?.GetCurrentPropertyValue(FocusClavier) is true, true, 600)
                    && flecheDroite() && ConfirmerEtat(Ouvert, true);
            }
            catch (Exception) { return false; }
        }

        private static System.Collections.Generic.IEnumerable<IUIAutomationElement> Tous(IUIAutomation uia, IntPtr fenetre, IUIAutomationCondition condition)
        {
            var liste = uia.ElementFromHandle(fenetre)?.FindAll(TreeScopeDescendants, condition);
            for (var i = 0; i < (liste?.Length ?? 0); i++)
            {
                if (liste?.GetElement(i) is { } element) { yield return element; }
            }
        }
#endif

        // Interfaces COM d'UIAutomationCore : seules les entrées utilisées sont typées, les autres tiennent leur place dans la vtable.
        [ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomation
        {
            void CompareElements();
            void CompareRuntimeIds();
            void GetRootElement();
            IUIAutomationElement? ElementFromHandle(IntPtr hwnd);
            void ElementFromPoint();
            void GetFocusedElement();
            void GetRootElementBuildCache();
            void ElementFromHandleBuildCache();
            void ElementFromPointBuildCache();
            void GetFocusedElementBuildCache();
            void CreateTreeWalker();
            void ControlViewWalker();
            void ContentViewWalker();
            void RawViewWalker();
            void RawViewCondition();
            void ControlViewCondition();
            void ContentViewCondition();
            void CreateCacheRequest();
            void CreateTrueCondition();
            void CreateFalseCondition();
            IUIAutomationCondition CreatePropertyCondition(Int32 propriete, [MarshalAs(UnmanagedType.Struct)] Object valeur);
            IUIAutomationCondition CreatePropertyConditionEx(Int32 propriete, [MarshalAs(UnmanagedType.Struct)] Object valeur, Int32 drapeaux);
            IUIAutomationCondition CreateAndCondition(IUIAutomationCondition a, IUIAutomationCondition b);
            void CreateAndConditionFromArray();
            void CreateAndConditionFromNativeArray();
            IUIAutomationCondition CreateOrCondition(IUIAutomationCondition a, IUIAutomationCondition b);
        }

        [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationElement
        {
            void SetFocus();
            void GetRuntimeId();
            IUIAutomationElement? FindFirst(Int32 portee, IUIAutomationCondition condition);
            IUIAutomationElementArray? FindAll(Int32 portee, IUIAutomationCondition condition);
            void FindFirstBuildCache();
            void FindAllBuildCache();
            void BuildUpdatedCache();
            [return: MarshalAs(UnmanagedType.Struct)]
            Object? GetCurrentPropertyValue(Int32 propriete);
            void GetCurrentPropertyValueEx();
            void GetCachedPropertyValue();
            void GetCachedPropertyValueEx();
            void GetCurrentPatternAs();
            void GetCachedPatternAs();
            [return: MarshalAs(UnmanagedType.IUnknown)]
            Object? GetCurrentPattern(Int32 motif);
        }

        [ComImport, Guid("352ffba8-0973-437c-a61f-f64cafd81df9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationCondition
        {
        }

        [ComImport, Guid("14314595-b4bc-4055-95f2-58f2e42c9855"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationElementArray
        {
            Int32 Length { get; }

            IUIAutomationElement? GetElement(Int32 index);
        }

        [ComImport, Guid("fb377fbe-8ea6-46d5-9c73-6499642d3059"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationInvokePattern
        {
            void Invoke();
        }

        [ComImport, Guid("94cf8058-9b8d-4ab9-8bfd-4cd0a33c8c70"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationTogglePattern
        {
            void Toggle();
        }

        [ComImport, Guid("88f4d42a-e881-459d-a77c-73bbbb7e02dc"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationScrollPattern
        {
            void Scroll();

            void SetScrollPercent(Double horizontal, Double vertical);
        }

        [ComImport, Guid("619be086-1f4e-4ee4-bafa-210128738730"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationExpandCollapsePattern
        {
            void Expand();

            void Collapse();

            Int32 CurrentExpandCollapseState { get; } // 1 : dépliée
        }
    }
}
