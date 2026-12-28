using System.Runtime.InteropServices;

namespace NexusKeypad.Tests;

// A throwaway SQLite file, written with Windows' own SQLite (the one the plugin reads with).
internal static class BaseSqlite
{
    public static void Executer(String fichier, String sql)
    {
        try
        {
            Assert.Equal(0, Ouvrir(fichier, out var connexion, 6, IntPtr.Zero)); // read, write, create
            try
            {
                Assert.Equal(0, Exec(connexion, sql, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero));
            }
            finally
            {
                _ = Fermer(connexion);
            }
        }
        catch (DllNotFoundException)
        {
            Assert.Skip("winsqlite3.dll is missing on this Windows.");
        }
    }

    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_open_v2", CallingConvention = CallingConvention.Cdecl, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern Int32 Ouvrir([MarshalAs(UnmanagedType.LPUTF8Str)] String chemin, out IntPtr connexion, Int32 mode, IntPtr systeme);

    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_exec", CallingConvention = CallingConvention.Cdecl, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern Int32 Exec(IntPtr connexion, [MarshalAs(UnmanagedType.LPUTF8Str)] String sql, IntPtr rappel, IntPtr argument, IntPtr erreur);

    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_close", CallingConvention = CallingConvention.Cdecl)]
    private static extern Int32 Fermer(IntPtr connexion);
}
