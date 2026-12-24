using System.Text.Json.Nodes;
using HookProgram = NexusKeypad.Hook.Program;

namespace NexusKeypad.Tests;

// End-of-turn notes of Claude and Antigravity (no sound played): one note per real end, none for a start, a sub-agent, a
// cancellation, a duplicate or Codex; the note belongs to the enabled plugin only. USERPROFILE and LOCALAPPDATA point to a
// temporary profile for the whole test (this collection runs alone).
[Collection(nameof(ProfilRedirige))]
public sealed class SonTests : IDisposable
{
    private readonly String _racine = Path.Combine(Path.GetTempPath(), "nexuskeypad-hook-son-" + Guid.NewGuid().ToString("N"));
    private readonly String _profilAvant = Environment.GetEnvironmentVariable("USERPROFILE");
    private readonly String _localAvant = Environment.GetEnvironmentVariable("LOCALAPPDATA");
    private readonly String _claudeAvant = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
    private Double _date = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    public SonTests()
    {
        Directory.CreateDirectory(this._racine);
        Environment.SetEnvironmentVariable("USERPROFILE", Path.Combine(this._racine, "profil"));
        Environment.SetEnvironmentVariable("LOCALAPPDATA", Path.Combine(this._racine, "local"));
        Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("USERPROFILE", this._profilAvant);
        Environment.SetEnvironmentVariable("LOCALAPPDATA", this._localAvant);
        Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", this._claudeAvant);
        Directory.Delete(this._racine, recursive: true);
    }

    private static void Verifier(Boolean condition, String message) => Assert.True(condition, message);

    private static JsonObject Charge(String id = "s1") => new() { ["conversationId"] = id, ["fullyIdle"] = true };

    private static JsonObject Claude(String id = "claude-main") => new() { ["session_id"] = id };

    private Boolean Noter(String evenement, JsonObject? charge = null, String agent = "antigravity") =>
        HookProgram.Noter(agent, evenement, charge ?? Charge(), ++this._date, this._racine);

    [Fact]
    public void Notes_d_Antigravity()
    {
        Verifier(!this.Noter("PreInvocation"), "Le démarrage ne sonne pas.");
        Verifier(this.Noter("Stop"), "Une fin complète demande sa note.");
        Verifier(!this.Noter("Stop"), "Un Stop terminal dupliqué reste silencieux.");
        Verifier(!this.Noter("PreInvocation"), "Le tour suivant réarme sans son.");
        Verifier(this.Noter("Stop"), "Le tour suivant a sa propre note.");

        this.Noter("PreInvocation");
        var sousAgent = Charge();
        sousAgent["fullyIdle"] = false;
        Verifier(!this.Noter("Stop", sousAgent), "Aucune note pendant le travail d'un sous-agent.");
        Verifier(this.Noter("Stop"), "Le vrai Stop final après le sous-agent sonne.");

        this.Noter("PreInvocation");
        var annule = Charge();
        annule["terminationReason"] = "USER_CANCELED";
        Verifier(!this.Noter("Stop", annule), "Une annulation reste silencieuse.");
        Verifier(!this.Noter("Stop"), "Un doublon terminal après annulation ne joue pas une fausse fin.");

        this.Noter("PreInvocation");
        var question = Charge();
        question["toolCall"] = new JsonObject { ["name"] = "ask_question" };
        Verifier(!this.Noter("PreToolUse", question), "Poser une question ne sonne pas avant le Stop.");
        Verifier(this.Noter("Stop"), "La fin de tour demandant une réponse garde sa note d'attention.");
        Verifier(!this.Noter("Stop"), "Une question terminale dupliquée ne sonne pas deux fois.");

        // Another conversation must not be silent because the first one already rang.
        Verifier(this.Noter("Stop", Charge("s2")), "Le dédoublonnage est propre à chaque session.");
        Verifier(!HookProgram.Noter("antigravity", "Stop", Charge("s2"), this._date - 100, this._racine),
            "Un ancien événement ne peut pas déclencher un son après une fin plus récente.");
        Verifier(!this.Noter("Stop", new JsonObject { ["session_id"] = "codex-test" }, "codex"),
            "Le helper n'ajoute pas de note au son propre de Codex.");
        Verifier(!this.Noter("Stop", new JsonObject()), "Une charge sans identité de session ne joue pas de note.");
    }

    [Fact]
    public void Notes_de_Claude()
    {
        Verifier(!this.Noter("UserPromptSubmit", Claude(), "claude"), "Le démarrage Claude réarme sans son.");
        Verifier(this.Noter("Stop", Claude(), "claude"), "Le Stop Claude demande sa propre note.");
        Verifier(!this.Noter("Stop", Claude(), "claude"), "Un doublon Stop Claude ne joue pas une seconde note.");
        this.Noter("UserPromptSubmit", Claude(), "claude");
        var demandeClaude = Claude();
        demandeClaude["tool_name"] = "AskUserQuestion";
        Verifier(!this.Noter("PreToolUse", demandeClaude, "claude"), "La question Claude n'annonce pas une fin avant Stop.");
        Verifier(this.Noter("Stop", Claude(), "claude"), "La fin Claude attendant l'utilisateur conserve sa note.");
        Verifier(!this.Noter("Stop", Claude(), "claude"), "La question terminale Claude ne sonne qu'une fois.");
        this.Noter("UserPromptSubmit", Claude(), "claude");
        var annulationClaude = Claude();
        annulationClaude["terminationReason"] = "USER_CANCELED";
        Verifier(!this.Noter("Stop", annulationClaude, "claude"), "Une annulation Claude reste silencieuse.");
        Verifier(!this.Noter("Stop", Claude(), "claude"), "Un doublon ne transforme pas l'annulation Claude en réussite.");
        this.Noter("UserPromptSubmit", Claude(), "claude");
        Verifier(this.Noter("Stop", Claude(), "claude"), "Le vrai tour suivant de Claude réarme sa note.");
        Verifier(!this.Noter("SubagentStop", Claude(), "claude"), "Une fin de sous-agent ne joue pas la note du parent Claude.");
        Verifier(!this.Noter("StopFailure", Claude(), "claude"), "Un échec Claude n'annonce pas une réussite sonore.");
        Verifier(!this.Noter("SessionEnd", Claude(), "claude"), "Fermer la session Claude ne rejoue pas sa note.");
        var sessionsClaude = Path.Combine(this._racine, "local", "Claude-Data", "compte", "claude-code-sessions");
        Directory.CreateDirectory(sessionsClaude);
        File.WriteAllText(Path.Combine(sessionsClaude, "local_child.json"), "{\"cliSessionId\":\"claude-child\",\"spawnedFrom\":\"claude-main\"}");
        this.Noter("UserPromptSubmit", Claude("claude-child"), "claude");
        Verifier(!this.Noter("Stop", Claude("claude-child"), "claude"), "Une session Claude spawnedFrom reste silencieuse.");
        Verifier(!this.Noter("Stop", Claude("claude-child"), "claude"), "Un doublon de session enfant reste silencieux.");
    }

    private String EtatClaude(String id = "claude-main") =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(this._racine, "claude", id + ".json")))!["state"]!.GetValue<String>();

    private static JsonObject Agent(String evenement, String appel, Boolean arrierePlan, String? agentId = null, String outil = "Agent")
    {
        var charge = Claude();
        charge["tool_name"] = outil;
        charge["tool_use_id"] = appel;
        charge["tool_input"] = new JsonObject { ["description"] = "x", ["prompt"] = "y", ["run_in_background"] = arrierePlan };
        if (evenement == "PostToolUse")
        {
            // Shape recorded in Claude Code transcripts (toolUseResult of a background Agent call).
            charge["tool_response"] = arrierePlan
                ? new JsonObject { ["isAsync"] = true, ["status"] = "async_launched", ["agentId"] = agentId }
                : new JsonObject { ["status"] = "completed", ["agentId"] = agentId, ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "report" }) };
        }

        return charge;
    }

    private static JsonObject FinAgent(String agentId)
    {
        var charge = Claude();
        charge["agent_id"] = agentId;
        charge["agent_type"] = "general-purpose";
        return charge;
    }

    [Fact]
    public void Sous_agents_en_arriere_plan_de_Claude()
    {
        this.Noter("UserPromptSubmit", Claude(), "claude");
        this.Noter("PreToolUse", Agent("PreToolUse", "toolu_1", true), "claude");
        this.Noter("PostToolUse", Agent("PostToolUse", "toolu_1", true, "a111"), "claude");
        Verifier(!this.Noter("Stop", Claude(), "claude"), "A turn ending while a background agent works plays no note.");
        Verifier(this.EtatClaude() == "bg", "Stop with one running background agent puts the pad in the background state.");
        this.Noter("PreToolUse", new JsonObject { ["session_id"] = "claude-main", ["tool_name"] = "Bash", ["agent_id"] = "a111" }, "claude");
        Verifier(this.EtatClaude() == "run", "The background agent's own tools keep the pad working.");
        Verifier(!this.Noter("SubagentStop", FinAgent("a111"), "claude"), "The last agent's end plays no note: Claude resumes to read its report.");
        Verifier(this.EtatClaude() == "done", "SubagentStop of the last background agent ends the turn.");
        this.Noter("PostToolUse", new JsonObject { ["session_id"] = "claude-main", ["tool_name"] = "Read" }, "claude");
        Verifier(this.Noter("Stop", Claude(), "claude"), "The turn that reads the report ends with the note.");
        Verifier(this.EtatClaude() == "done", "Then the pad shows the end.");

        // Two agents (one launched under the old tool name Task, its id given only in text): the pad works until both end.
        this.Noter("UserPromptSubmit", Claude(), "claude");
        this.Noter("PreToolUse", Agent("PreToolUse", "toolu_2", true), "claude");
        this.Noter("PostToolUse", Agent("PostToolUse", "toolu_2", true, "a222"), "claude");
        var texte = Agent("PreToolUse", "toolu_3", false, outil: "Task");
        texte["tool_response"] = new JsonArray(new JsonObject
        {
            ["type"] = "text", ["text"] = "Async agent launched successfully.\nagentId: a333 (internal ID)",
        });
        this.Noter("PostToolUse", texte, "claude");
        Verifier(!this.Noter("Stop", Claude(), "claude") && this.EtatClaude() == "bg", "Two background agents: in the background.");
        this.Noter("SubagentStop", FinAgent("a222"), "claude");
        Verifier(this.EtatClaude() == "bg", "One agent still works: still in the background.");
        this.Noter("SubagentStop", FinAgent("agent-a333"), "claude");
        Verifier(this.EtatClaude() == "done", "The last of them ends the wait.");

        // A foreground Agent call does not count: its Stop is a normal end with its note.
        this.Noter("UserPromptSubmit", Claude(), "claude");
        this.Noter("PreToolUse", Agent("PreToolUse", "toolu_4", false), "claude");
        this.Noter("PostToolUse", Agent("PostToolUse", "toolu_4", false, "a444"), "claude");
        this.Noter("SubagentStop", FinAgent("a444"), "claude");
        Verifier(this.Noter("Stop", Claude(), "claude"), "A foreground agent's turn ends with its note.");
        Verifier(this.EtatClaude() == "done", "A foreground agent does not keep the pad working.");
        Verifier(!this.Noter("SubagentStop", FinAgent("a999"), "claude") && this.EtatClaude() == "done",
            "An unknown agent's end changes nothing.");

        // A question at the end of the turn stays a question, even with background agents running.
        this.Noter("UserPromptSubmit", Claude(), "claude");
        this.Noter("PostToolUse", Agent("PostToolUse", "toolu_5", true, "a555"), "claude");
        var question = Claude();
        question["tool_name"] = "AskUserQuestion";
        this.Noter("PreToolUse", question, "claude");
        Verifier(this.Noter("Stop", Claude(), "claude") && this.EtatClaude() == "wait", "A question still asks for the user, with its note.");
        Verifier(!this.Noter("SubagentStop", FinAgent("a555"), "claude") && this.EtatClaude() == "wait", "The question outlives the agent.");

        // A hook started before the Stop but written after it (background hooks) still records the agent's end.
        this.Noter("UserPromptSubmit", Claude(), "claude");
        this.Noter("PostToolUse", Agent("PostToolUse", "toolu_6", true, "a666"), "claude");
        var avant = ++this._date;
        this.Noter("Stop", Claude(), "claude");
        Verifier(!HookProgram.Noter("claude", "SubagentStop", FinAgent("a666"), avant, this._racine) && this.EtatClaude() == "done",
            "A late SubagentStop of the last agent still ends the wait.");

        // Only Claude tracks agents: Antigravity keeps its fullyIdle rule.
        var agy = Charge("agy-agents");
        agy["toolCall"] = new JsonObject { ["name"] = "Agent" };
        agy["tool_input"] = new JsonObject { ["run_in_background"] = true };
        agy["tool_use_id"] = "x";
        this.Noter("PreToolUse", agy);
        Verifier(this.Noter("Stop", Charge("agy-agents")), "Antigravity's Stop is unchanged.");
    }

    // Lines of a Claude Code transcript (shapes read in its .jsonl files): a background command's launch, a later
    // tool result that only quotes the same words, and the notification of its end.
    private static String Lancement(String id, DateTimeOffset quand) => new JsonObject
    {
        ["type"] = "user", ["timestamp"] = quand.ToString("O"),
        ["message"] = new JsonObject
        {
            ["role"] = "user",
            ["content"] = new JsonArray(new JsonObject
            {
                ["type"] = "tool_result", ["tool_use_id"] = "toolu_" + id,
                ["content"] = $"Command running in background with ID: {id}. Output is being written to: C:\\x\\{id}.output.",
            }),
        },
    }.ToJsonString();

    private static String Fin(String id, Boolean file) => file
        ? new JsonObject { ["type"] = "queue-operation", ["operation"] = "enqueue", ["content"] = $"<task-notification>\n<task-id>{id}</task-id>\n<status>completed</status>" }.ToJsonString()
        : new JsonObject { ["type"] = "user", ["message"] = new JsonObject { ["role"] = "user", ["content"] = $"<task-notification>\n<task-id>{id}</task-id>\n<status>failed</status>" } }.ToJsonString();

    private static String Citation(String id) => new JsonObject
    {
        ["type"] = "user",
        ["message"] = new JsonObject
        {
            ["role"] = "user",
            ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_result", ["content"] = $"grep: <task-id>{id}</task-id> found" }),
        },
    }.ToJsonString();

    [Fact]
    public void Commandes_en_arriere_plan_de_Claude()
    {
        var journal = Path.Combine(this._racine, "transcript.jsonl");
        var maintenant = DateTimeOffset.UtcNow;
        File.WriteAllLines(journal, [Lancement("b1", maintenant.AddMinutes(-5)), Lancement("b2", maintenant.AddMinutes(-4)), Citation("b1")]);
        Verifier(HookProgram.TachesEnFond(journal, maintenant) == 2, "Two launched commands, a quoted id is not an end: two running.");
        File.AppendAllLines(journal, [Fin("b1", file: true)]);
        Verifier(HookProgram.TachesEnFond(journal, maintenant) == 1, "A queued notification ends its command.");
        Verifier(HookProgram.TachesEnFond(journal, maintenant.AddHours(3)) == 0, "A launch older than 2 h no longer counts.");
        // The last line is still being written when the Stop hook reads the transcript: it only costs itself.
        var coupe = Path.Combine(this._racine, "transcript-coupe.jsonl");
        var entiere = Fin("b8", file: true);
        File.WriteAllLines(coupe, [Lancement("b9", maintenant.AddMinutes(-1)), entiere[..(entiere.IndexOf("task-id", StringComparison.Ordinal) + 9)]]);
        Verifier(HookProgram.TachesEnFond(coupe, maintenant) == 1, "A truncated line does not hide the commands already read.");
        Verifier(HookProgram.TachesEnFond(Path.Combine(this._racine, "absent.jsonl"), maintenant) == 0, "No transcript: nothing running.");

        var stop = Claude();
        stop["transcript_path"] = journal;
        this.Noter("UserPromptSubmit", Claude(), "claude");
        Verifier(!this.Noter("Stop", stop, "claude") && this.EtatClaude() == "bg",
            "A turn ending while a background command runs plays no note and shows the background state.");
        File.AppendAllLines(journal, [Fin("b2", file: false)]);
        this.Noter("PreToolUse", new JsonObject { ["session_id"] = "claude-main", ["tool_name"] = "Read" }, "claude");
        Verifier(this.Noter("Stop", stop, "claude") && this.EtatClaude() == "done", "Once every command has ended, the next Stop is a real end, with its note.");

        // A background agent ending while a command still runs keeps the background state.
        File.AppendAllLines(journal, [Lancement("b3", maintenant)]);
        this.Noter("UserPromptSubmit", Claude(), "claude");
        this.Noter("PostToolUse", Agent("PostToolUse", "toolu_7", true, "a777"), "claude");
        this.Noter("Stop", stop, "claude");
        var fin = FinAgent("a777");
        fin["transcript_path"] = journal;
        Verifier(!this.Noter("SubagentStop", fin, "claude") && this.EtatClaude() == "bg", "The agent ended, the command still runs: background.");
    }

    [Fact]
    public void L_outil_lance_est_note()
    {
        this.Noter("PreToolUse", new JsonObject { ["session_id"] = "claude-main", ["tool_name"] = "PowerShell" }, "claude");
        var fichier = JsonNode.Parse(File.ReadAllText(Path.Combine(this._racine, "claude", "claude-main.json")))!;
        Verifier(fichier["state"]?.GetValue<String>() == "run" && fichier["tool"] is null,
            "PreToolUse keeps the AI working; no tool is recorded since a long tool no longer means background (11/11).");
    }

    [Fact]
    public void La_note_appartient_au_plugin_active()
    {
        var recu = Path.Combine(this._racine, "local", "NexusKeypad", "connecteurs", "etats", "antigravity.json");
        var config = Path.Combine(this._racine, "profil", ".gemini", "config", "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(recu)!);
        Directory.CreateDirectory(Path.GetDirectoryName(config)!);
        File.WriteAllText(config, "{\"plugins\":{\"nexus-keypad\":{\"enabled\":true}}}");
        Verifier(!NexusKeypad.Hook.Son.AppartientAuPlugin("antigravity"), "Une installation ancienne n'ajoute pas une seconde source de son.");
        File.WriteAllText(recu, "{\"active\":true,\"hookOwner\":\"plugin\"}");
        Verifier(NexusKeypad.Hook.Son.AppartientAuPlugin("antigravity"), "Le plugin activé possède sa note.");
        File.WriteAllText(config, "{\"plugins\":{\"nexus-keypad\":{\"enabled\":false}}}");
        Verifier(!NexusKeypad.Hook.Son.AppartientAuPlugin("antigravity"), "Le bouton désactiver du plugin coupe aussi son son.");
        File.WriteAllText(config, "{\"plugins\":{\"nexus-keypad\":{\"enabled\":true}}}");
        File.WriteAllText(recu, "{\"active\":false,\"hookOwner\":\"plugin\"}");
        Verifier(!NexusKeypad.Hook.Son.AppartientAuPlugin("antigravity"), "La désactivation du connecteur coupe le son.");
        File.WriteAllText(recu, "illisible");
        Verifier(!NexusKeypad.Hook.Son.AppartientAuPlugin("antigravity"), "Une configuration illisible reste silencieuse.");

        var recuClaude = Path.Combine(this._racine, "local", "NexusKeypad", "connecteurs", "etats", "claude.json");
        var configClaude = Path.Combine(this._racine, "profil", ".claude", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(configClaude)!);
        File.WriteAllText(configClaude, "{\"enabledPlugins\":{\"nexus-keypad@nexus\":true}}");
        File.WriteAllText(recuClaude, "{\"active\":true,\"hookOwner\":\"plugin\",\"identity\":\"nexus-keypad@nexus\"}");
        Verifier(NexusKeypad.Hook.Son.AppartientAuPlugin("claude"), "Le plugin privé Claude actif possède sa note.");
        File.WriteAllText(configClaude, "{\"enabledPlugins\":{\"nexus-keypad@nexus\":false}}");
        Verifier(!NexusKeypad.Hook.Son.AppartientAuPlugin("claude"), "Le bouton désactiver Claude coupe sa note.");
        File.WriteAllText(configClaude, "{\"enabledPlugins\":{\"nexus-keypad@nexuskeypad\":true}}");
        File.WriteAllText(recuClaude, "{\"active\":true,\"hookOwner\":\"plugin\",\"identity\":\"nexus-keypad@nexuskeypad\"}");
        Verifier(NexusKeypad.Hook.Son.AppartientAuPlugin("claude"), "Le plugin public Claude possède aussi sa note native.");
        File.WriteAllText(recuClaude, "{\"active\":false,\"hookOwner\":\"plugin\",\"identity\":\"nexus-keypad@nexuskeypad\"}");
        Verifier(!NexusKeypad.Hook.Son.AppartientAuPlugin("claude"), "Désactiver le connecteur Claude coupe sa note.");
        Verifier(!NexusKeypad.Hook.Son.AppartientAuPlugin("codex"), "Le helper n'intercepte jamais le son natif de Codex.");
    }

    [Fact]
    public void Une_note_non_jouee_n_est_notee_que_si_la_session_Windows_est_connectee()
    {
        var recu = Path.Combine(this._racine, "local", "NexusKeypad", "connecteurs", "etats", "antigravity.json");
        var config = Path.Combine(this._racine, "profil", ".gemini", "config", "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(recu)!);
        Directory.CreateDirectory(Path.GetDirectoryName(config)!);
        File.WriteAllText(config, "{\"plugins\":{\"nexus-keypad\":{\"enabled\":true}}}");
        File.WriteAllText(recu, "{\"active\":true,\"hookOwner\":\"plugin\"}");
        var journal = Path.Combine(this._racine, "hook.log");
        var (actifAvant, cheminAvant) = (Loupedeck.TrinitePlugin.JournalHook.Actif, Loupedeck.TrinitePlugin.JournalHook.Chemin);
        (Loupedeck.TrinitePlugin.JournalHook.Actif, Loupedeck.TrinitePlugin.JournalHook.Chemin) = (true, journal);
        try
        {
            var ordre = new List<String>();
            void Jouer(Boolean reussi, Int32 etat) => NexusKeypad.Hook.Son.Jouer("antigravity",
                _ => { ordre.Add("note"); return reussi; }, () => { ordre.Add("session"); return etat; });

            Jouer(reussi: true, etat: 0);
            Verifier(String.Join(',', ordre) == "note" && !File.Exists(journal), "A played note reads no session state and logs nothing.");
            Jouer(reussi: false, etat: NexusKeypad.Hook.Son.SessionDeconnectee);
            Verifier(String.Join(',', ordre) == "note,note,session" && !File.Exists(journal), "Disconnected session: the note is tried first, its failure is not logged.");
            Jouer(reussi: false, etat: 0);
            Jouer(reussi: false, etat: -1);
            Verifier(File.ReadAllLines(journal).Count(l => l.Contains("note de fin de tour non jouée", StringComparison.Ordinal)) == 2,
                "Connected session, or an unreadable state: the failure stays logged.");
        }
        finally
        {
            (Loupedeck.TrinitePlugin.JournalHook.Actif, Loupedeck.TrinitePlugin.JournalHook.Chemin) = (actifAvant, cheminAvant);
        }

        Verifier(NexusKeypad.Hook.Son.EtatSession() is >= 0 and <= 9, "Windows gives the state of this process's session.");
    }

    [Fact]
    public void Deux_notes_WAV_distinctes_embarquees()
    {
        using var wav = typeof(HookProgram).Assembly.GetManifestResourceStream("NexusKeypad.Hook.antigravity.wav");
        Verifier(wav is { Length: > 44 }, "Le son est embarqué dans le paquet public.");
        Span<Byte> entete = stackalloc Byte[12];
        _ = wav!.Read(entete);
        Verifier(entete[..4].SequenceEqual("RIFF"u8) && entete[8..].SequenceEqual("WAVE"u8), "L'asset est un WAV lisible.");
        using var wavClaude = typeof(HookProgram).Assembly.GetManifestResourceStream("NexusKeypad.Hook.claude.wav");
        Verifier(wavClaude is { Length: > 44 }, "Le WAV Claude est aussi embarqué dans le paquet public.");
        _ = wavClaude!.Read(entete);
        Verifier(entete[..4].SequenceEqual("RIFF"u8) && entete[8..].SequenceEqual("WAVE"u8), "Le WAV Claude est lisible.");
        using var copieClaude = new MemoryStream();
        using var copieAgy = new MemoryStream();
        wavClaude.CopyTo(copieClaude);
        wav.CopyTo(copieAgy);
        Verifier(!copieClaude.ToArray().SequenceEqual(copieAgy.ToArray()), "Claude et AGY gardent deux notes distinctes.");
    }
}
