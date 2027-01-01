using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

namespace NexusKeypad.Tests;

// The Explorer launch broker, up to the launch itself: `started` throws, so ShellExecute is never reached.
public sealed class UserApplicationTests
{
    private sealed class JusteAvant : Exception;

    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();

    [Fact]
    public void Lancements_simultanes_des_le_premier_usage()
    {
        // The updates key opens the Store and Windows Update at once: on the first use in the process, one of them failed
        // (duplicate key in .NET's shared cache of type libraries). Only test of this process to reach the broker.
        Assert.SkipWhen(GetShellWindow() == IntPtr.Zero, "No interactive Explorer shell in this session.");
        const Int32 nombre = 8;
        using var depart = new Barrier(nombre);
        var erreurs = new Exception[nombre];
        var fils = Enumerable.Range(0, nombre).Select(i => new Thread(() =>
        {
            depart.SignalAndWait();
            try { UserApplication.Start(new ProcessStartInfo("nexuskeypad-test:"), () => throw new JusteAvant()); }
            catch (Exception e) { erreurs[i] = e; }
        })).ToArray();
        foreach (var fil in fils) { fil.Start(); }
        foreach (var fil in fils) { fil.Join(); }
        Assert.All(erreurs, e => Assert.IsType<JusteAvant>(e));
    }

    [Fact]
    public void Aucune_liaison_dynamique_dans_le_lancement()
    {
        // The race above depends on timing: the `dynamic` binder that caused it leaves its call sites in nested types.
        Assert.DoesNotContain(typeof(UserApplication).GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public),
            t => t.GetFields(BindingFlags.Static | BindingFlags.Public).Any(f => typeof(System.Runtime.CompilerServices.CallSite).IsAssignableFrom(f.FieldType)));
    }
}
