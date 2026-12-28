namespace Loupedeck.TrinitePlugin
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Runtime.InteropServices;
    using System.Text.Json;

    // Ce que l'appli Codex tient pour lu ou non lu : ce qui éteint sur le pad une fin déjà vue dans Codex.
    public sealed partial class Observateur
    {
        private const String CleNonLusCodex = "electron-thread-read-state-v1";

        // Une fin, puis le temps que Codex l'ait notée non lue si l'utilisateur n'est pas sur cette conversation.
        private static readonly TimeSpan DelaiNonLuCodex = TimeSpan.FromSeconds(3);

        // Les non-lus au dernier relevé, gardés d'un démarrage à l'autre avec les regards (GarderVues) : ce qui a changé pendant
        // que le plugin était arrêté se voit au premier relevé (28/12/2026 : une fin remise en non lue restait éteinte).
        private HashSet<String>? _nonLusCodex = ChargerNonLus(DossierVues);
        private Boolean _nonLusCodexLus; // relus à ce tour : sinon rien n'est déduit
        private Boolean _codexRegarde; // Codex devant, écran allumé

        // Une conversation qui sort des non-lus a été lue dans Codex ; « Marquer comme non lu » (Ctrl+Shift+U) rallume la
        // fin déjà vue. Format absent ou changé, base prise : rien n'est déduit à ce tour.
        private void SuivreNonLusCodex()
        {
            var nonLus = LireNonLusCodex(DossierCodex);
            this._nonLusCodexLus = nonLus is not null;
            if (nonLus is null)
            {
                return;
            }

            var (lues, remises) = EcartNonLus(this._nonLusCodex, nonLus);
            foreach (var id in lues)
            {
                this.MarquerVu(1, id);
            }

            foreach (var id in remises)
            {
                this._vues.TryRemove($"1:{id}", out _);
            }

            if (this._nonLusCodex is null || lues.Length + remises.Length > 0)
            {
                // Gardé tout de suite, sans les 5 s des autres regards : un arrêt dans l'intervalle perdait ce changement.
                this._vuesChangees = true;
                this._vuesGardees = DateTime.MinValue;
            }

            this._nonLusCodex = nonLus;
        }

        // Entre deux relevés : les conversations lues dans Codex, et celles devenues ou remises non lues. Sans relevé d'avant,
        // rien n'est déduit : rallumer tous les non-lus rallumerait des fins déjà vues sur le pad (05/11).
        internal static (String[] Lues, String[] Remises) EcartNonLus(IReadOnlySet<String>? avant, IReadOnlySet<String> maintenant) =>
            avant is null ? ([], []) : (avant.Where(i => !maintenant.Contains(i)).ToArray(), maintenant.Where(i => !avant.Contains(i)).ToArray());

        internal static HashSet<String>? ChargerNonLus(String dossier)
        {
            try
            {
                var fichier = Path.Combine(dossier, "non-lus-codex.json");
                return File.Exists(fichier) ? JsonSerializer.Deserialize<HashSet<String>>(File.ReadAllText(fichier)) : null;
            }
            catch (Exception)
            {
                return null; // illisible : comme un premier démarrage
            }
        }

        internal static void GarderNonLus(String dossier, IReadOnlySet<String> nonLus)
        {
            var fichier = Path.Combine(dossier, "non-lus-codex.json");
            File.WriteAllText(fichier + ".tmp", JsonSerializer.Serialize(nonLus));
            File.Move(fichier + ".tmp", fichier, overwrite: true);
        }

        // Fin ou question d'une conversation que Codex, devant l'utilisateur, ne compte pas parmi ses non-lus : elle est
        // sous ses yeux. Affichée, elle n'entre pas dans les non-lus, donc n'en sort jamais : elle clignotait jusqu'à un appui
        // sur le pad (28/12/2026).
        internal static Boolean LuDansCodex(Boolean codexRegarde, IReadOnlySet<String>? nonLus, String id, Etat etat, DateTime depuis, DateTime maintenant) =>
            codexRegarde && nonLus is not null && etat is Etat.Fini or Etat.Attend
            && maintenant - depuis >= DelaiNonLuCodex && !nonLus.Contains(id);

        // Depuis le 27/11/2026, Codex tient ses réglages dans .codex-global-state.sqlite (table settings) et n'écrit plus
        // .codex-global-state.json, lu seulement quand la base n'existe pas. La base est relue à chaque tour (une ligne, par
        // sa clé) : la date d'un fichier que Codex garde ouvert est mise à jour en retard par Windows.
        internal static HashSet<String>? LireNonLusCodex(String dossier)
        {
            try
            {
                var bdd = Path.Combine(dossier, ".codex-global-state.sqlite");
                if (File.Exists(bdd))
                {
                    return ReglageCodex(bdd, CleNonLusCodex) is { } valeur ? NonLusCodex($"{{\"{CleNonLusCodex}\":{valeur}}}") : null;
                }

                var fichier = Path.Combine(dossier, ".codex-global-state.json");
                return File.Exists(fichier) ? NonLusCodex(Connecteurs.LireTexte(fichier)) : null;
            }
            catch (Exception)
            {
                return null; // en cours d'écriture : relu au tour suivant
            }
        }

        internal static HashSet<String>? NonLusCodex(String json)
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty(CleNonLusCodex, out var etat) || etat.ValueKind != JsonValueKind.Object
                || !etat.TryGetProperty("unreadByIdentity", out var parIdentite) || parIdentite.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            // Un niveau inattendu : la forme a changé. Passé sous silence, « rien de non lu » éteignait des alertes.
            var ids = new HashSet<String>(StringComparer.Ordinal);
            foreach (var identite in parIdentite.EnumerateObject())
            {
                if (identite.Value.ValueKind != JsonValueKind.Object)
                {
                    return null;
                }

                foreach (var hote in identite.Value.EnumerateObject())
                {
                    if (hote.Value.ValueKind != JsonValueKind.Array || hote.Value.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String))
                    {
                        return null;
                    }

                    ids.UnionWith(hote.Value.EnumerateArray().Select(x => x.GetString()!));
                }
            }

            return ids;
        }

        // Valeur d'un réglage de Codex, base ouverte en lecture seule par le SQLite de Windows ; null si absente ou prise.
        private static String? ReglageCodex(String bdd, String cle)
        {
            IntPtr connexion = IntPtr.Zero, requete = IntPtr.Zero;
            try
            {
                if (SqliteOuvrir(bdd, out connexion, 1, IntPtr.Zero) != 0)
                {
                    return null;
                }

                _ = SqliteAttendre(connexion, 50);
                return SqlitePreparer(connexion, $"SELECT value FROM settings WHERE scope='global' AND key='{cle}'", -1, out requete, IntPtr.Zero) == 0
                    && SqliteAvancer(requete) == 100
                    ? Marshal.PtrToStringUTF8(SqliteTexte(requete, 0))
                    : null;
            }
            finally
            {
                _ = SqliteFinir(requete); // sans effet sur un pointeur nul
                _ = SqliteFermer(connexion);
            }
        }

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_open_v2", CallingConvention = CallingConvention.Cdecl, BestFitMapping = false, ThrowOnUnmappableChar = true)]
        private static extern Int32 SqliteOuvrir([MarshalAs(UnmanagedType.LPUTF8Str)] String chemin, out IntPtr connexion, Int32 mode, IntPtr systeme);

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_busy_timeout", CallingConvention = CallingConvention.Cdecl)]
        private static extern Int32 SqliteAttendre(IntPtr connexion, Int32 millisecondes);

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_prepare_v2", CallingConvention = CallingConvention.Cdecl, BestFitMapping = false, ThrowOnUnmappableChar = true)]
        private static extern Int32 SqlitePreparer(IntPtr connexion, [MarshalAs(UnmanagedType.LPUTF8Str)] String sql, Int32 taille, out IntPtr requete, IntPtr suite);

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_step", CallingConvention = CallingConvention.Cdecl)]
        private static extern Int32 SqliteAvancer(IntPtr requete);

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_column_text", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr SqliteTexte(IntPtr requete, Int32 colonne);

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_finalize", CallingConvention = CallingConvention.Cdecl)]
        private static extern Int32 SqliteFinir(IntPtr requete);

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_close", CallingConvention = CallingConvention.Cdecl)]
        private static extern Int32 SqliteFermer(IntPtr connexion);
    }
}
