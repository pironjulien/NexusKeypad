using System.Text.Json;
using Loupedeck.TrinitePlugin;

namespace NexusKeypad.Tests;

// Codex quota from the rate_limits of its session logs (Codex LB, the account aggregator, stopped on 27/11/2026): each
// window recognised by its length, the long gauge taking the week or else the longest window Codex reports.
public sealed class QuotaCodexTests
{
    // « @n@ » : la remise à zéro dans n heures (secondes Unix).
    private static Quota Lire(String limites)
    {
        limites = System.Text.RegularExpressions.Regex.Replace(limites, "@(-?[0-9]+)@", m => Dans(Int32.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)).ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var doc = JsonDocument.Parse(limites);
        return Observateur.QuotaCodexLimites(doc.RootElement);
    }

    private static Int64 Dans(Int32 heures) => DateTimeOffset.UtcNow.AddHours(heures).ToUnixTimeSeconds();

    [Fact]
    public void Cinq_heures_et_semaine()
    {
        var q = Lire("""{"primary":{"used_percent":20.0,"window_minutes":300,"resets_at":@2@},"secondary":{"used_percent":45.0,"window_minutes":10080,"resets_at":@50@}}""");
        Assert.Equal(0.2, q.Cinq!.Value, 9);
        Assert.Equal(0.45, q.Semaine!.Value, 9);
    }

    [Fact]
    public void Forfait_a_fenetre_unique_de_30_jours()
    {
        // Real reading of 14/12/2026: plan "free", a single 30-day window, no 5-hour or weekly one.
        var q = Lire("""{"limit_id":"codex","primary":{"used_percent":6.0,"window_minutes":43200,"resets_at":@200@},"secondary":null}""");
        Assert.Null(q.Cinq);
        Assert.Equal(0.06, q.Semaine!.Value, 9);
    }

    [Fact]
    public void Fenetre_passee_remise_a_zero_et_fenetre_inconnue_ignoree()
    {
        var q = Lire("""{"primary":{"used_percent":90.0,"window_minutes":300,"resets_at":@-1@},"secondary":{"used_percent":30.0,"window_minutes":120}}""");
        Assert.Equal(0, q.Cinq!.Value, 9);
        Assert.Null(q.Semaine);
    }
}
