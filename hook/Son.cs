// Notes distinctes de Claude et d'Antigravity, livrées dans le même exécutable public, sans Python ni chemin privé.
namespace NexusKeypad.Hook;

using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

internal static class Son
{
    internal static bool AppartientAuPlugin(string agent)
    {
        if (agent is not ("claude" or "antigravity")) { return false; }
        try
        {
            var local = Environment.GetEnvironmentVariable("LOCALAPPDATA")
                ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var recu = Path.Combine(local, "NexusKeypad", "connecteurs", "etats", agent + ".json");
            return JsonNode.Parse(File.ReadAllText(recu))?["hookOwner"]?.GetValue<string>() == "plugin"
                && Loupedeck.TrinitePlugin.Connecteurs.EvenementsActifs(agent);
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static void Demander(string agent)
    {
        if (!AppartientAuPlugin(agent)) { return; }
        // Les flux redirigés empêchent le fils de retenir les tubes JSON du hook parent.
        var commande = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        commande.ArgumentList.Add("--play-note");
        commande.ArgumentList.Add(agent);
        using var enfant = Process.Start(commande);
        enfant?.StandardInput.Close();
    }

    // Dépendances remplaçables par les tests : lecture du son (réussie ou non), état de la session Windows.
    internal static void Jouer(string agent, Func<byte[], bool>? lire = null, Func<int>? etatSession = null)
    {
        // Un arrêt/désactivation entre le Stop et le démarrage du fils reste silencieux.
        if (!AppartientAuPlugin(agent)) { return; }
        using var source = Assembly.GetExecutingAssembly().GetManifestResourceStream($"NexusKeypad.Hook.{agent}.wav");
        if (source is null) { return; }
        using var octets = new MemoryStream();
        source.CopyTo(octets);
        // SND_MEMORY | SND_NODEFAULT, synchrone dans ce processus détaché. Aucun bip en cas d'échec.
        lire ??= son => PlaySound(son, IntPtr.Zero, 0x0004 | 0x0002);
        // Session Windows déconnectée : personne n'écoute, l'échec est attendu et ne se note pas (14 lignes le 22/12).
        // Lue après l'échec, jamais avant : une note qui peut être jouée l'est toujours.
        if (!lire(octets.ToArray()) && (etatSession ?? EtatSession)() != SessionDeconnectee)
        {
            Loupedeck.TrinitePlugin.JournalHook.Ecrire("WARN", "note de fin de tour non jouée");
        }
    }

    internal const int SessionDeconnectee = 4; // WTSDisconnected

    // État (WTS_CONNECTSTATE_CLASS) de la session Windows de ce processus ; -1 : illisible.
    internal static int EtatSession()
    {
        // WTS_CURRENT_SERVER_HANDLE, WTS_CURRENT_SESSION, WTSConnectState
        if (!WTSQuerySessionInformation(IntPtr.Zero, -1, 8, out var etat, out _)) { return -1; }
        try { return Marshal.ReadInt32(etat); }
        finally { WTSFreeMemory(etat); }
    }

    [DllImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQuerySessionInformation(IntPtr serveur, int session, int information, out IntPtr valeur, out uint octets);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memoire);

    [DllImport("winmm.dll", EntryPoint = "PlaySoundW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySound(byte[] son, IntPtr module, uint flags);
}
