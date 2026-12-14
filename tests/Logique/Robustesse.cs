// Robustesse des lecteurs de fichiers écrits par d'autres applis (journaux de Codex, publications du sidecar d'Antigravity) :
// tests de propriétés FsCheck, sur des entrées quelconques et sur des lignes réelles abîmées au hasard. Un plantage y
// coupait la lecture des états du pad ; une valeur hors de 0 à 1 faussait une jauge.
using FsCheck;
using FsCheck.Fluent;
using Loupedeck.TrinitePlugin;

namespace NexusKeypad.Tests;

public static class Robustesse
{
    private static readonly Config Essais = Config.QuickThrowOnFailure.WithMaxTest(2000).WithQuietOnSuccess(true);

    public static void Tout(Action<Boolean, String> vrai, String[] modeles, String page)
    {
        var maintenant = new DateTime(2026, 10, 27, 21, 0, 0, DateTimeKind.Utc);

        // Une ligne réelle abîmée : un caractère quelconque inséré, ou un morceau retiré, à une place quelconque.
        String Abimer(String ligne, Int32 place, Int32 longueur, Char c, Boolean retirer)
        {
            var i = place % (ligne.Length + 1);
            return retirer ? ligne.Remove(i, Math.Min(longueur % 8, ligne.Length - i)) : ligne.Insert(i, c.ToString());
        }

        Essayer(vrai, "journal Codex quelconque : jamais d'exception", () =>
            Prop.ForAll<String[]>(lignes =>
            {
                Observateur.EtatJournalCodex((lignes ?? []).Select(l => l ?? ""), false, maintenant);
                Observateur.EtatJournalCodex((lignes ?? []).Select(l => l ?? ""), true, maintenant);
            }));

        Essayer(vrai, "journal Codex réel abîmé : jamais d'exception", () =>
            Prop.ForAll<NonNegativeInt[], Char, Boolean>((n, c, retirer) =>
            {
                var lignes = modeles.ToArray();
                var k = Nombre(n, 0) % lignes.Length;
                // Deux fois sur trois, un caractère qui casse un JSON (« \ », « " », « { »).
                var insere = (Nombre(n, 3) % 3) switch { 0 => '\\', 1 => '"', _ => Nombre(n, 4) % 2 == 0 ? '{' : c };
                lignes[k] = Abimer(lignes[k], Nombre(n, 1), Nombre(n, 2), insere, retirer);
                Observateur.EtatJournalCodex(lignes, false, maintenant);
            }));

        // Cas trouvé à la main : un échappement que JSON refuse dans le dernier message d'un tour.
        Essayer(vrai, "dernier message au mauvais échappement : jamais d'exception", () =>
            Prop.ForAll<Char>(c =>
            {
                var ligne = $$$"""{"timestamp":"2026-10-27T20:51:12.000Z","type":"event_msg","payload":{"type":"task_complete","last_agent_message":"Re\{{{c}}}lecture ?"}}""";
                Observateur.EtatJournalCodex([ligne], false, maintenant);
            }));

        Essayer(vrai, "publication de quota d'Antigravity quelconque ou abîmée : jamais d'exception, parts de 0 à 1", () =>
            Prop.ForAll<String, NonNegativeInt[], Char>((texte, n, c) =>
            {
                foreach (var entree in new[] { texte ?? "", Abimer(page, Nombre(n, 0), Nombre(n, 1), c, Nombre(n, 2) % 2 == 0) })
                {
                    var q = QuotaAntigravity.AnalyserApi(entree, out _);
                    var parts = new[] { q?.Cinq, q?.Semaine }.Concat(q?.Groupes.Select(g => (Double?)g.Utilise) ?? []);
                    if (parts.Any(p => p is < 0 or > 1 || p is Double d && Double.IsNaN(d)))
                    {
                        throw new InvalidOperationException($"part hors de 0 à 1 pour « {entree} »");
                    }

                    Observateur.LignesAgy(entree, maintenant);
                }
            }));

        Essayer(vrai, "historique de quota Claude quelconque : jamais d'exception, parts de 0 à 1", () =>
            Prop.ForAll<String>(texte =>
            {
                var q = Observateur.QuotaHistoriqueClaude(texte, maintenant);
                if (q?.Cinq is Double c && (c < 0 || c > 1)) throw new InvalidOperationException($"cinq {c}");
                if (q?.Semaine is Double s && (s < 0 || s > 1)) throw new InvalidOperationException($"semaine {s}");
            }));

        Essayer(vrai, "historique de quota Claude abîmé : jamais d'exception", () =>
            Prop.ForAll<NonNegativeInt[], Char, Boolean>((n, c, retirer) =>
            {
                var modele = """{"version":2,"samples":[{"t":1793221096102,"org":"e35395a4","u":{"fh":9,"sd":69}}]}""";
                var modifie = Abimer(modele, Nombre(n, 0), Nombre(n, 1), c, retirer);
                Observateur.QuotaHistoriqueClaude(modifie, maintenant);
            }));

        Essayer(vrai, "conversation Claude active : jamais d'exception sur entrées arbitraires", () =>
            Prop.ForAll<Tuple<String, String>, DateTime, Int32>((textes, date, etatInt) =>
            {
                var (titre, affiche) = textes;
                var etat = (Etat)(Math.Abs(etatInt) % 6);
                var conv = new Conversation(0, "id", titre ?? "", etat, date, date, true);
                Observateur.ConversationClaudeActive(conv, affiche, maintenant);
            }));
    }

    // n-ième nombre tiré (0 s'il en manque).
    private static Int32 Nombre(NonNegativeInt[] n, Int32 i) => n is not null && i < n.Length ? n[i].Get : 0;

    private static void Essayer(Action<Boolean, String> vrai, String regle, Func<Property> propriete)
    {
        try
        {
            Check.One(Essais, propriete());
            vrai(true, regle);
        }
        catch (Exception e)
        {
            vrai(false, $"{regle} : {e.Message.Trim()}"); // diagnostic entier : contre-exemple réduit et graine
        }
    }
}
