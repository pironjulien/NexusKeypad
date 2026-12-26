using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NexusKeypad.Tests;

// The published nexuskeypad-hook.exe itself (Native AOT, as shipped in the plugin package), run in temporary profiles:
// live states of Claude and Antigravity (rules recorded on etat.py, the original version retired on 26/10), the passive
// Codex contract (temporary folders only: never the real plugins folder nor the real Logi service).
public sealed class ExecutableTests : IDisposable
{
    private const String Choix = "mcp__ccd_turn__wrap_up"; // the app's end-of-turn box: a question when "ask" is filled

    private readonly String _d = Directory.CreateTempSubdirectory("nexuskeypad-hook-exe-").FullName;

    public void Dispose()
    {
        for (var essai = 0; ; essai++)
        {
            try
            {
                Directory.Delete(this._d, recursive: true);
                return;
            }
            catch (IOException) when (essai < 50)
            {
                Thread.Sleep(100); // a detached fake agent may still be finishing
            }
        }
    }

    internal sealed record Sortie(Int32 Code, String Stdout, String Stderr);

    // Runs the executable with the given profile; no window, stdin closed after the input.
    internal static Sortie Lancer(IEnumerable<String> arguments, String entree, IDictionary<String, String?> environnement, Int32 delai = 30000)
    {
        Assert.True(File.Exists(Entree.Hook), $"nexuskeypad-hook.exe is not published at {Entree.Hook} (the test build publishes it).");
        var info = new ProcessStartInfo(Entree.Hook)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var a in arguments)
        {
            info.ArgumentList.Add(a);
        }

        foreach (var (cle, valeur) in environnement)
        {
            if (valeur is null)
            {
                info.Environment.Remove(cle);
            }
            else
            {
                info.Environment[cle] = valeur;
            }
        }

        using var processus = Process.Start(info)!;
        var stdout = processus.StandardOutput.ReadToEndAsync();
        var stderr = processus.StandardError.ReadToEndAsync();
        processus.StandardInput.Write(entree);
        processus.StandardInput.Close();
        if (!processus.WaitForExit(delai))
        {
            processus.Kill();
            Assert.Fail($"nexuskeypad-hook {String.Join(' ', arguments)}: no exit after {delai} ms.");
        }

        return new(processus.ExitCode, stdout.Result, stderr.Result);
    }

    private Sortie Etat(String agent, String evenement, String entree = "{}")
    {
        var sortie = Lancer([agent, evenement], entree, new Dictionary<String, String?>
        {
            ["USERPROFILE"] = this._d, ["LOCALAPPDATA"] = Path.Combine(this._d, "local"), ["CLAUDE_CONFIG_DIR"] = null,
        });
        Assert.Equal(0, sortie.Code);
        return sortie;
    }

    private static JsonNode Json(String texte) => JsonNode.Parse(texte)!;

    private String Trinite(String agent) => Path.Combine(this._d, ".nexus", "trinite", agent);

    [Fact]
    public void Connecteur_desactive_ne_publie_plus()
    {
        var recus = Path.Combine(this._d, "local", "NexusKeypad", "connecteurs", "etats");
        Directory.CreateDirectory(recus);
        foreach (var agent in new[] { "claude", "antigravity" })
        {
            File.WriteAllText(Path.Combine(recus, agent + ".json"), "{\"active\":false}");
            var sortie = this.Etat(agent, "PreToolUse", "{\"session_id\":\"s1\",\"conversationId\":\"s1\"}");
            Assert.True(JsonNode.DeepEquals(Json(sortie.Stdout), Json(agent == "antigravity" ? "{\"decision\":\"allow\"}" : "{}")), agent);
            Assert.False(File.Exists(Path.Combine(this.Trinite(agent), "s1.json")), agent);
        }
    }

    // Active connector of an AI in the test profile; returns the app's own settings file and the content that keeps it on.
    private (String Fichier, String Contenu) Reglages(String agent)
    {
        var recus = Directory.CreateDirectory(Path.Combine(this._d, "local", "NexusKeypad", "connecteurs", "etats")).FullName;
        File.WriteAllText(Path.Combine(recus, agent + ".json"), """{"active":true,"identity":"nexus-keypad@nexus-plugins"}""");
        var (dossier, nom, contenu) = agent switch
        {
            "claude" => (".claude", "settings.json", """{"enabledPlugins":{"nexus-keypad@nexus-plugins":true}}"""),
            "codex" => (".codex", "config.toml", "model = \"m\"\n[plugins.\"nexus-keypad@nexus-plugins\"]\nenabled = true\n"),
            _ => (Path.Combine(".gemini", "config"), "config.json", """{"plugins":{"nexus-keypad":{"enabled":true}}}"""),
        };
        return (Path.Combine(Directory.CreateDirectory(Path.Combine(this._d, dossier)).FullName, nom), contenu);
    }

    // An event that must reach the pad: a permission request (Antigravity has none: its question).
    private void Demande(String agent)
    {
        if (agent == "codex")
        {
            this.Codex("PermissionRequest", JsonSerializer.Serialize(new { session_id = "s1", turn_id = "t1", transcript_path = this.TranscriptCodex(), tool_name = "Bash" }));
        }
        else if (agent == "claude")
        {
            this.Etat(agent, "PermissionRequest", """{"session_id":"s1","tool_name":"Bash"}""");
        }
        else
        {
            this.Etat(agent, "PreToolUse", """{"conversationId":"s1","toolCall":{"name":"ask_question"}}""");
        }
    }

    // The hook reads the AI app's own settings before each event (is the connector still on?). While the app was saving
    // them, that read failed or met half a file, "off" was the answer, and a permission or a question was lost in silence.
    // Codex: a config.toml cut before the plugin's entry is still valid TOML, so it reads as "off", not as an error.
    [Theory]
    [InlineData("claude", "ouvert")]
    [InlineData("claude", "verrouille")]
    [InlineData("claude", "vide")]
    [InlineData("claude", "absent")]
    [InlineData("codex", "ouvert")]
    [InlineData("codex", "verrouille")]
    [InlineData("codex", "vide")]
    [InlineData("codex", "coupe")]
    [InlineData("codex", "absent")]
    [InlineData("antigravity", "verrouille")]
    [InlineData("antigravity", "vide")]
    [InlineData("antigravity", "absent")]
    public async Task Reglages_en_cours_d_ecriture_ne_perdent_pas_l_evenement(String agent, String cas)
    {
        var (reglages, contenu) = this.Reglages(agent);
        await File.WriteAllTextAsync(reglages, contenu, TestContext.Current.CancellationToken);
        if (cas == "absent")
        {
            File.Delete(reglages);
            var retour = Task.Run(async () =>
            {
                await Task.Delay(150);
                await File.WriteAllTextAsync(reglages, contenu);
            }, TestContext.Current.CancellationToken);
            this.Demande(agent);
            await retour;
        }
        else
        {
            var ecriture = new FileStream(reglages, FileMode.Open, FileAccess.Write, cas == "verrouille" ? FileShare.None : FileShare.ReadWrite | FileShare.Delete);
            var octets = Encoding.UTF8.GetBytes(contenu);
            var ecrits = cas switch { "vide" => 0, "coupe" => contenu.IndexOf('['), _ => octets.Length };
            ecriture.SetLength(ecrits);
            ecriture.Position = ecrits;
            var fin = Task.Run(async () =>
            {
                await using (ecriture)
                {
                    await Task.Delay(cas == "ouvert" ? 1000 : 150); // left open: read at once, never waited for
                    ecriture.Write(octets.AsSpan(ecrits));
                }
            }, TestContext.Current.CancellationToken);
            this.Demande(agent);
            await fin;
        }

        var etat = Path.Combine(this.Trinite(agent), "s1.json");
        Assert.True(File.Exists(etat), "The event was lost.");
        Assert.Equal(agent == "antigravity" ? "wait" : "perm", (String)Json(await File.ReadAllTextAsync(etat, TestContext.Current.CancellationToken))["state"]!);
    }

    // Settings that stay unreadable still count as "off" (the off switch stays strong), but the loss is written to the
    // hook's log; a connector really switched off drops its events without a line.
    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    [InlineData("antigravity")]
    public void Reglages_illisibles_se_notent_au_journal_pas_un_connecteur_coupe(String agent)
    {
        var (reglages, contenu) = this.Reglages(agent);
        File.WriteAllText(reglages, contenu.Replace("true", "false", StringComparison.Ordinal));
        this.Demande(agent);
        Assert.False(File.Exists(this.JournalHook), "Switched off: nothing to report.");

        File.WriteAllText(reglages, contenu);
        using (new FileStream(reglages, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            this.Demande(agent);
        }

        File.Delete(reglages);
        this.Demande(agent);
        Assert.False(File.Exists(Path.Combine(this.Trinite(agent), "s1.json")));
        var journal = File.ReadAllLines(this.JournalHook);
        Assert.Equal(2, journal.Length);
        Assert.Matches($@"\| WARN  \| {agent} \w+ \| réglages de l'IA illisibles, événement perdu : IOException 0x80070020", journal[0]);
        Assert.Matches($@"\| WARN  \| {agent} \w+ \| réglages de l'IA illisibles, événement perdu : FileNotFoundException 0x80070002", journal[1]);
        Assert.DoesNotContain(this._d, String.Join('\n', journal), StringComparison.OrdinalIgnoreCase);
    }

    // Windows PowerShell 5.1 (Out-File, ">") saves UTF-16 with its byte order mark: such settings stay readable.
    [Fact]
    public void Reglages_en_UTF16_restent_lus()
    {
        var (reglages, contenu) = this.Reglages("claude");
        File.WriteAllText(reglages, contenu, Encoding.Unicode);
        this.Demande("claude");
        Assert.True(File.Exists(Path.Combine(this.Trinite("claude"), "s1.json")), "The event was lost.");
    }

    // (agent, event, payload, state before, last message of the turn, expected state).
    public static TheoryData<String, String, String, String?, String?, String> Cas => new()
    {
        { "claude", "UserPromptSubmit", "{}", "wait", null, "run" }, // turn resumed
        { "claude", "PreToolUse", """{"tool_name":"Bash"}""", "wait", null, "run" },
        { "claude", "PreToolUse", """{"tool_name":"AskUserQuestion"}""", null, null, "wait" },
        { "claude", "PreToolUse", $$$"""{"tool_name":"{{{Choix}}}","tool_input":{"ask":"On y va ?"}}""", null, null, "ask" },
        { "claude", "PreToolUse", $$$"""{"tool_name":"{{{Choix}}}","tool_input":{}}""", null, null, "run" },
        { "claude", "PostToolUse", $$$"""{"tool_name":"{{{Choix}}}"}""", "ask", null, "ask" }, // the box keeps its question until Stop
        { "claude", "PostToolUse", """{"tool_name":"Bash"}""", "perm", null, "run" }, // permission granted
        { "claude", "PostToolUseFailure", """{"tool_name":"Bash"}""", "perm", null, "run" }, // granted, the tool failed
        { "claude", "Notification", """{"notification_type":"permission_prompt"}""", null, null, "perm" },
        { "claude", "Notification", """{"message":"Claude needs your Permission"}""", null, null, "perm" },
        { "claude", "Notification", """{"message":"idle"}""", "run", null, "run" },
        { "claude", "Notification", """{"notification_type":"agent_needs_input"}""", "run", null, "wait" },
        { "claude", "Notification", """{"notification_type":"elicitation_dialog"}""", "run", null, "wait" },
        { "claude", "PermissionRequest", """{"tool_name":"Bash"}""", "run", null, "perm" },
        { "claude", "Elicitation", "{}", "run", null, "wait" },
        { "claude", "ElicitationResult", "{}", "wait", null, "run" },
        { "claude", "Stop", """{"last_assistant_message":"On publie ?"}""", null, "C'est fait.", "wait" }, // the official field wins
        { "antigravity", "Stop", """{"terminationReason":"error","error":"model crashed"}""", "run", null, "error" },
        { "antigravity", "Stop", """{"terminationReason":"error","error":"RESOURCE_EXHAUSTED: quota"}""", "run", null, "limit" },
        { "antigravity", "Stop", """{"terminationReason":"max_steps_exceeded"}""", "run", null, "error" },
        { "antigravity", "Stop", """{"terminationReason":"model_stop"}""", "run", null, "done" },
        { "claude", "Interrupt", """{"source":"user","reason":"stop","via":"client"}""", "run", null, "repos" }, // Échap : arrêté, pas fini
        { "claude", "StopFailure", """{"error":"rate_limit"}""", null, null, "limit" },
        { "claude", "StopFailure", """{"error_type":"billing_error"}""", null, null, "limit" },
        { "claude", "StopFailure", """{"error_type":"server_error"}""", null, null, "error" },
        { "claude", "Stop", "{}", "ask", null, "wait" },
        { "claude", "Stop", "{}", "perm", null, "done" }, // refused: the turn ends, no more padlock
        { "claude", "Stop", "{}", null, "C'est fait.", "done" },
        { "claude", "Stop", "{}", null, "On le pousse ?", "wait" },
        { "claude", "Stop", "{}", null, "Tu valides **?**", "wait" },
        { "claude", "Stop", "{}", null, "« Prêt ? »", "wait" },
        { "claude", "SessionEnd", "{}", "run", null, "end" },
        { "antigravity", "PreInvocation", "{}", "done", null, "run" },
        { "antigravity", "PostToolUse", "{}", "wait", null, "run" },
        { "antigravity", "Stop", """{"terminationReason":"USER_CANCELED"}""", "run", null, "repos" },
        { "antigravity", "Stop", """{"terminationReason":"USER_CANCELED","fullyIdle":false}""", "run", null, "bg" },
        { "antigravity", "PreToolUse", """{"toolCall":{"name":"ask_question"}}""", null, null, "wait" },
        { "antigravity", "PreToolUse", """{"toolCall":{"name":"run_command"}}""", null, null, "run" },
        { "antigravity", "Stop", """{"fullyIdle":false}""", null, null, "bg" }, // a sub-agent is still working: in the background
        { "antigravity", "Stop", """{"transcriptPath":"<morceaux>"}""", null, null, "wait" }, // PLANNER_RESPONSE ending with "?"
        { "antigravity", "Inconnu", "{}", "run", null, "run" },
    };

    [Theory]
    [MemberData(nameof(Cas))]
    public void Regles_des_etats(String agent, String evenement, String charge, String? avant, String? texte, String attendu)
    {
        var morceaux = Path.Combine(this._d, "chunks");
        Directory.CreateDirectory(morceaux);
        File.WriteAllText(Path.Combine(morceaux, "00000001.jsonl"),
            JsonSerializer.Serialize(new { type = "PLANNER_RESPONSE", content = "Je relance ?" }) + "\n");
        var objet = Json(charge).AsObject();
        if (objet["transcriptPath"]?.GetValue<String>() == "<morceaux>")
        {
            objet["transcriptPath"] = morceaux;
        }

        objet[agent == "claude" ? "session_id" : "conversationId"] = "s1";
        if (texte is not null)
        {
            var journal = Path.Combine(this._d, "t.jsonl");
            var ligne = new JsonObject
            {
                ["type"] = "assistant",
                ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = texte }) },
            };
            File.WriteAllText(journal, ligne.ToJsonString() + "\n");
            objet["transcript_path"] = journal;
        }

        var dossier = this.Trinite(agent);
        Directory.CreateDirectory(dossier);
        var fichier = Path.Combine(dossier, "s1.json");
        if (avant is not null)
        {
            File.WriteAllText(fichier, JsonSerializer.Serialize(new { state = avant, at = 1.0, @event = "x" }));
        }

        var sortie = this.Etat(agent, evenement, objet.ToJsonString());
        // Antigravity's PreToolUse: without "allow" it REFUSES the tool (all its tools blocked on 23/10).
        var voulu = agent == "antigravity" && evenement == "PreToolUse" ? "{\"decision\":\"allow\"}" : "{}";
        Assert.True(JsonNode.DeepEquals(Json(sortie.Stdout), Json(voulu)), $"{agent} {evenement}: {sortie.Stdout}");
        var obtenu = File.Exists(fichier) ? Json(File.ReadAllText(fichier))["state"]!.GetValue<String>() : null;
        Assert.Equal(attendu, obtenu);
        Assert.All(Directory.GetFiles(dossier), f => Assert.Equal(".json", Path.GetExtension(f))); // neither lock nor temporary
    }

    [Fact]
    public void Evenement_en_retard_ignore()
    {
        // Background hooks: a PreToolUse sent before the Stop but written after it must not replace it.
        var dossier = this.Trinite("claude");
        Directory.CreateDirectory(dossier);
        File.WriteAllText(Path.Combine(dossier, "s1.json"), JsonSerializer.Serialize(new { state = "done", at = 9e12, @event = "Stop" }));
        this.Etat("claude", "PreToolUse", JsonSerializer.Serialize(new { session_id = "s1", tool_name = "Bash" }));
        Assert.Equal("done", Json(File.ReadAllText(Path.Combine(dossier, "s1.json")))["state"]!.GetValue<String>());
        Assert.Equal(["s1.json"], Directory.GetFiles(dossier).Select(Path.GetFileName)); // neither lock nor temporary
    }

    [Fact]
    public void Entree_vide_ou_illisible()
    {
        foreach (var entree in new[] { "", "pas du json" })
        {
            Assert.Equal("{}", this.Etat("claude", "Stop", entree).Stdout.Trim());
        }

        Assert.Equal("done", Json(File.ReadAllText(Path.Combine(this.Trinite("claude"), "defaut.json")))["state"]!.GetValue<String>());
    }

    [Fact]
    public void Connecteur_Codex_declare_ses_hooks_vers_le_programme_installe_sans_doublon()
    {
        // The shipped executable, next to its package's connectors as in the plugin folder, sets up Codex in a throwaway
        // profile that already enables nexus-keypad from both Nexus catalogs: one plugin keeps the hooks, the others go off.
        var paquet = Path.Combine(this._d, "Plugins", "NexusKeypad", "bin");
        Directory.CreateDirectory(paquet);
        var exe = Path.Combine(paquet, "nexuskeypad-hook.exe");
        File.Copy(Entree.Hook, exe);
        foreach (var fichier in Directory.EnumerateFiles(Path.Combine(Entree.Depot, "connecteurs"), "*", SearchOption.AllDirectories))
        {
            var cible = Path.Combine(paquet, "connecteurs", Path.GetRelativePath(Path.Combine(Entree.Depot, "connecteurs"), fichier));
            Directory.CreateDirectory(Path.GetDirectoryName(cible)!);
            File.Copy(fichier, cible);
        }

        var quota = Path.Combine(paquet, "claude-quota", "nexuskeypad-quota", "hooks", "register.ts");
        Directory.CreateDirectory(Path.GetDirectoryName(quota)!);
        File.Copy(Path.Combine(Entree.Depot, "claude-quota", "nexuskeypad-quota", "hooks", "register.ts"), quota);
        var config = Path.Combine(this._d, ".codex", "config.toml");
        Directory.CreateDirectory(Path.GetDirectoryName(config)!);
        // Without NexusSystem's catalog in Codex: the connector's personal copy; another enabled copy is turned off.
        File.WriteAllText(config, "[plugins.\"nexus-keypad@nexus\"]\nenabled = true\n");
        var profil = new Dictionary<String, String?> { ["USERPROFILE"] = this._d, ["LOCALAPPDATA"] = Path.Combine(this._d, "local"), ["CLAUDE_CONFIG_DIR"] = null };
        Sortie Connecteur(String action)
        {
            var info = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in new[] { "connecteur", "codex", action }) { info.ArgumentList.Add(a); }
            foreach (var (cle, valeur) in profil) { if (valeur is null) { info.Environment.Remove(cle); } else { info.Environment[cle] = valeur; } }
            using var p = Process.Start(info)!;
            var o = p.StandardOutput.ReadToEndAsync();
            var e = p.StandardError.ReadToEndAsync();
            Assert.True(p.WaitForExit(30000));
            return new(p.ExitCode, o.Result, e.Result);
        }

        for (var fois = 0; fois < 2; fois++)
        {
            var active = Connecteur("enable");
            Assert.True(active.Code == 0 && Json(active.Stdout)["state"]!.GetValue<String>() == "Pret", active.Stdout + active.Stderr);
        }

        var texte = File.ReadAllText(config);
        Assert.Contains("[plugins.\"nexus-keypad@nexus\"]\nenabled = false", texte.Replace("\r\n", "\n"));
        var manifeste = Path.Combine(this._d, ".codex", "plugins", "nexus-keypad", ".codex-plugin", "plugin.json");
        var hooks = Json(File.ReadAllText(manifeste))["hooks"]!["hooks"]!.AsObject();
        Assert.Equal(10, hooks.Count);
        const String Prefixe = "cmd.exe /d /c \"%LOCALAPPDATA%\\NexusKeypad\\hook\\nexuskeypad-hook.exe\" codex ";
        foreach (var (evenement, groupes) in hooks)
        {
            Assert.Single(groupes!.AsArray());
            var commande = groupes![0]!["hooks"]![0]!["command"]!.GetValue<String>();
            Assert.Equal(Prefixe + evenement, commande);
        }
        // %LOCALAPPDATA% names the program the connector installed there.
        Assert.True(File.Exists(Path.Combine(profil["LOCALAPPDATA"]!, "NexusKeypad", "hook", "nexuskeypad-hook.exe")));

        Assert.Equal("Pret", Json(Connecteur("status").Stdout)["state"]!.GetValue<String>());
    }

    [Fact]
    public async Task Mise_a_jour_sous_un_hook_en_cours_ne_le_casse_pas()
    {
        // NexusFree 1.3.3's failure (a single-file .NET program re-reading its own file after an update renamed it and put
        // the new version in its place) must not exist here: the hook is Native AOT, its code mapped once by Windows. A
        // real hook is started and held in the middle of its work (stdin open), then both update moves are tried on its
        // file: an in-place overwrite (robocopy, File.Move overwrite) is refused while it runs, and a rename followed by a
        // different file at its path leaves the running hook working to the end.
        var bin = Path.Combine(this._d, "Plugins", "NexusKeypad", "bin");
        Directory.CreateDirectory(bin);
        var exe = Path.Combine(bin, "nexuskeypad-hook.exe");
        File.Copy(Entree.Hook, exe);
        var nouvelle = Path.Combine(this._d, "nouvelle.exe");
        File.WriteAllBytes(nouvelle, Enumerable.Repeat((Byte)0xCC, 64 * 1024).ToArray()); // any read of it would fail
        var info = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var a in new[] { "claude", "Stop" }) { info.ArgumentList.Add(a); }
        info.Environment["USERPROFILE"] = this._d;
        info.Environment["LOCALAPPDATA"] = Path.Combine(this._d, "local");
        info.Environment.Remove("CLAUDE_CONFIG_DIR");
        var annulation = TestContext.Current.CancellationToken;
        using var processus = Process.Start(info)!;
        var stdout = processus.StandardOutput.ReadToEndAsync(annulation);
        var stderr = processus.StandardError.ReadToEndAsync(annulation);
        await Task.Delay(500, annulation); // started, waiting for its input
        Assert.False(processus.HasExited, "the hook should wait for its input");

        Assert.ThrowsAny<Exception>(() => File.Copy(nouvelle, exe, overwrite: true));
        Assert.ThrowsAny<Exception>(() => File.Move(nouvelle, exe, overwrite: true));
        File.Move(exe, exe + ".old");
        File.Copy(nouvelle, exe);

        processus.StandardInput.Write(JsonSerializer.Serialize(new { session_id = "s1", last_assistant_message = "C'est fait." }));
        processus.StandardInput.Close();
        Assert.True(processus.WaitForExit(30000), "the running hook hung after its file was replaced");
        Assert.Equal(0, processus.ExitCode);
        Assert.Equal("{}", (await stdout).Trim());
        Assert.Equal("", await stderr);
        Assert.Equal("done", Json(File.ReadAllText(Path.Combine(this.Trinite("claude"), "s1.json")))["state"]!.GetValue<String>());
    }

    // --- Passive Codex contract: outputs never decide, incomplete input creates no state, disabling stops observation.

    private Sortie Codex(String evenement, String charge)
    {
        var sortie = Lancer(["codex", evenement], charge, new Dictionary<String, String?>
        {
            ["USERPROFILE"] = this._d, ["LOCALAPPDATA"] = Path.Combine(this._d, "local"),
        }, delai: 3000);
        Assert.Equal(0, sortie.Code);
        Assert.True(JsonNode.DeepEquals(Json(sortie.Stdout), Json("{}")), sortie.Stdout);
        Assert.Equal("", sortie.Stderr);
        return sortie;
    }

    private String TranscriptCodex()
    {
        var transcript = Path.Combine(this._d, "transcript.jsonl");
        File.WriteAllText(transcript, JsonSerializer.Serialize(new { type = "session_meta", payload = new { id = "s1", source = "vscode", thread_source = "user" } }) + "\n");
        return transcript;
    }

    [Fact]
    public void Codex_sorties_ne_decident_jamais()
    {
        var transcript = this.TranscriptCodex();
        var fichier = Path.Combine(this.Trinite("codex"), "s1.json");
        foreach (var (evenement, detail) in new (String, Object)[]
        {
            ("SessionStart", new { }), ("UserPromptSubmit", new { }),
            ("PreToolUse", new { tool_use_id = "a", tool_name = "Bash" }),
            ("PermissionRequest", new { tool_name = "Bash" }),
            ("PostToolUse", new { tool_use_id = "a", tool_name = "Bash" }),
            ("Stop", new { last_assistant_message = "Fini." }), ("Interrupt", new { }), ("SessionEnd", new { }),
        })
        {
            var charge = JsonSerializer.SerializeToNode(detail)!.AsObject();
            charge["session_id"] = "s1";
            charge["turn_id"] = "t1";
            charge["transcript_path"] = transcript;
            this.Codex(evenement, charge.ToJsonString());
            var attendu = evenement switch { "UserPromptSubmit" => "run", "PermissionRequest" => "perm", "PostToolUse" => "run", "Stop" => "done", _ => null };
            if (attendu is not null)
            {
                Assert.Equal(attendu, Json(File.ReadAllText(fichier))["state"]!.GetValue<String>());
            }
        }

        Assert.Equal("end", Json(File.ReadAllText(fichier))["state"]!.GetValue<String>());
    }

    [Fact]
    public void Codex_entree_incomplete_ne_cree_pas_d_etat()
    {
        foreach (var charge in new[] { "", "{", "[]", "{}", """{"session_id":"../s1","turn_id":"t1"}""" })
        {
            this.Codex("Stop", charge);
        }

        Assert.False(Directory.Exists(this.Trinite("codex")));
    }

    [Fact]
    public void Codex_desactivation_conserve_le_flux_et_coupe_l_observation()
    {
        var recus = Path.Combine(this._d, "local", "NexusKeypad", "connecteurs", "etats");
        Directory.CreateDirectory(recus);
        var recu = Path.Combine(recus, "codex.json");
        File.WriteAllText(recu, """{"active":true,"identity":"nexus-keypad@personal"}""");
        Directory.CreateDirectory(Path.Combine(this._d, ".codex"));
        File.WriteAllText(Path.Combine(this._d, ".codex", "config.toml"), "[plugins.\"nexus-keypad@personal\"]\nenabled = true\n");
        var transcript = this.TranscriptCodex();
        this.Codex("UserPromptSubmit", JsonSerializer.Serialize(new { session_id = "s1", turn_id = "t1", transcript_path = transcript }));
        var fichier = Path.Combine(this.Trinite("codex"), "s1.json");
        var avant = File.ReadAllBytes(fichier);
        File.WriteAllText(recu, """{"active":false,"identity":"nexus-keypad@personal"}""");
        this.Codex("PreToolUse", JsonSerializer.Serialize(new { session_id = "s1", turn_id = "t1", transcript_path = transcript, tool_use_id = "a", tool_name = "Bash" }));
        Assert.Equal(avant, File.ReadAllBytes(fichier));
    }

    private const String Secret = "Texte de conversation 9c41";

    private String JournalHook => Path.Combine(this._d, ".nexus", "trinite", "logs", "hook.log");

    // The hook swallowed every failure in a silent catch (and its PluginLog wrote nothing): a broken state folder left
    // the pad wrong with no trace. Failures now go to ~\.nexus\trinite\logs\hook.log (outside AppData, which Claude's
    // MSIX container redirects), with the agent and event, the exception's type and a cleaned message start, never the
    // conversation; the AI still gets its answer at once.
    [Fact]
    public void Echec_du_hook_ecrit_au_journal_sans_gener_l_IA()
    {
        Directory.CreateDirectory(Path.Combine(this._d, ".nexus", "trinite"));
        File.WriteAllText(this.Trinite("claude"), "un fichier à la place du dossier des états");
        var sortie = this.Etat("claude", "Stop", JsonSerializer.Serialize(new { session_id = "s1", last_assistant_message = Secret, prompt = Secret }));
        Assert.Equal("{}", sortie.Stdout.Trim());
        var journal = File.ReadAllText(this.JournalHook);
        Assert.Matches(@"\| ERROR \| claude Stop \| hook interrompu : IOException 0x[0-9A-F]{8}", journal);
        Assert.DoesNotContain(Secret, journal, StringComparison.Ordinal);
        Assert.DoesNotContain(this._d, journal, StringComparison.OrdinalIgnoreCase); // no path

        File.Delete(this.Trinite("claude"));
        this.Etat("claude", "Stop", "Zpas du json");
        journal = File.ReadAllText(this.JournalHook);
        Assert.Matches(@"\| WARN  \| claude Stop \| entrée du hook illisible, lue vide : Json\w*Exception 0x[0-9A-F]{8} - ExpectedStartOfValueNotFound\r?\n", journal);
        Assert.DoesNotContain("Z", journal.Split('\n')[^2], StringComparison.Ordinal); // not even one character of the input

        // Codex: a state that cannot be written is logged too, and its session receipt still says it was not published.
        var transcript = this.TranscriptCodex();
        File.WriteAllText(this.Trinite("codex"), "un fichier à la place du dossier des états");
        this.Codex("UserPromptSubmit", JsonSerializer.Serialize(new { session_id = "s1", turn_id = "t1", transcript_path = transcript, prompt = Secret }));
        journal = File.ReadAllText(this.JournalHook);
        Assert.Contains("| ERROR | codex UserPromptSubmit | état Codex non écrit : IOException", journal, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, journal, StringComparison.Ordinal);
    }

    // 06/12: "hook interrompu : UnauthorizedAccessException 0x80070005 - UnauthorizedAccess_IODenied_NoPathName", with no
    // file named: File.Move gives no path when the state file it replaces is held open without delete sharing (here as a
    // reader would). The line now names the file the hook was writing, from the profile, never the profile's own path.
    [Fact]
    public void Refus_d_ecriture_nomme_le_fichier_vise()
    {
        Directory.CreateDirectory(this.Trinite("claude"));
        var etat = Path.Combine(this.Trinite("claude"), "s1.json");
        File.WriteAllText(etat, """{"state":"working","at":1,"event":"UserPromptSubmit"}""");
        using (new FileStream(etat, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var sortie = this.Etat("claude", "Stop", JsonSerializer.Serialize(new { session_id = "s1", last_assistant_message = Secret }));
            Assert.Equal("{}", sortie.Stdout.Trim());
        }

        var journal = File.ReadAllText(this.JournalHook);
        Assert.Matches(@"\| ERROR \| claude Stop \| hook interrompu : UnauthorizedAccessException 0x80070005 - \w+ \(~\\\.nexus\\trinite\\claude\\s1\.json\)\r?\n", journal);
        Assert.DoesNotContain(this._d, journal, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Secret, journal, StringComparison.Ordinal);
    }

    [Fact]
    public void Journal_du_hook_borne_par_rotation()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(this.JournalHook)!);
        File.WriteAllText(this.JournalHook, new String('x', 512 * 1024));
        this.Etat("antigravity", "Stop", "pas du json");
        Assert.Equal(512 * 1024, new FileInfo(Path.ChangeExtension(this.JournalHook, ".1.log")).Length);
        Assert.Contains("antigravity Stop | entrée du hook illisible", File.ReadAllText(this.JournalHook), StringComparison.Ordinal);
        Assert.True(new FileInfo(this.JournalHook).Length < 1024);
    }

    // Only Codex had a per-session receipt telling a missing hook from an event received but ignored: Claude and
    // Antigravity get the same one, ~\.nexus\trinite\diagnostics\<agent>\<session>.json, without any conversation text.
    [Fact]
    public void Accuse_de_session_pour_Claude_et_Antigravity()
    {
        foreach (var agent in new[] { "claude", "antigravity" })
        {
            var accuse = Path.Combine(this._d, ".nexus", "trinite", "diagnostics", agent, "s1.json");
            this.Etat(agent, "PreToolUse", JsonSerializer.Serialize(new { session_id = "s1", conversationId = "s1", tool_name = "Bash", tool_input = new { command = Secret } }));
            var lu = Json(File.ReadAllText(accuse));
            Assert.Equal(1, lu["schema"]!.GetValue<Int32>());
            Assert.Equal("PreToolUse", lu["event"]!.GetValue<String>());
            Assert.True(lu["published"]!.GetValue<Boolean>(), agent);
            Assert.Equal("state_written", lu["reason"]!.GetValue<String>());
            Assert.DoesNotContain(Secret, File.ReadAllText(accuse), StringComparison.Ordinal);

            // An event older than the state already written: received, but ignored.
            var etat = Path.Combine(this.Trinite(agent), "s1.json");
            File.WriteAllText(etat, JsonSerializer.Serialize(new { state = "done", at = 9e12, @event = "Stop" }));
            this.Etat(agent, "PreToolUse", JsonSerializer.Serialize(new { session_id = "s1", conversationId = "s1", tool_name = "Bash" }));
            lu = Json(File.ReadAllText(accuse));
            Assert.False(lu["published"]!.GetValue<Boolean>(), agent);
            Assert.Equal("older_event", lu["reason"]!.GetValue<String>());
            Assert.Equal(["s1.json"], Directory.GetFiles(Path.GetDirectoryName(accuse)!).Select(Path.GetFileName)); // no temporary left
        }
    }

    // « connecteur <app> status » names where to read this AI's failures.
    [Fact]
    public void Statut_du_connecteur_donne_les_journaux()
    {
        var sortie = Lancer(["connecteur", "claude", "status"], "", new Dictionary<String, String?>
        {
            ["USERPROFILE"] = this._d, ["LOCALAPPDATA"] = Path.Combine(this._d, "local"), ["CLAUDE_CONFIG_DIR"] = null,
        });
        var journaux = Json(sortie.Stdout)["logs"]!;
        Assert.Equal(Path.Combine(this._d, "local", "NexusKeypad", "logs"), journaux["pad"]!.GetValue<String>());
        Assert.Equal(this.JournalHook, journaux["hook"]!.GetValue<String>());
        Assert.Equal(this.Trinite("claude"), journaux["states"]!.GetValue<String>());
        Assert.Equal(Path.Combine(this._d, ".nexus", "trinite", "diagnostics", "claude"), journaux["sessionDiagnostics"]!.GetValue<String>());
        Assert.Equal(Path.Combine(this._d, ".nexus", "journal", "keypad", "claude"), journaux["keys"]!.GetValue<String>());
    }
}
