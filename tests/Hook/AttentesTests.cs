using System.Text.Json.Nodes;
using HookProgram = NexusKeypad.Hook.Program;

namespace NexusKeypad.Tests;

// The keypad's purpose: the key blinks as long as Claude waits for the user. Its sub-agents send their events under the
// same session, with their agent_id: until 1.12.2, a background sub-agent's next tool replaced the pending question or
// permission by "working" (21/12: a question stopped blinking 10 seconds after it was asked).
public sealed class AttentesTests : IDisposable
{
    private readonly String _racine = Directory.CreateTempSubdirectory("nexuskeypad-attentes-").FullName;
    private Double _date = 1000;

    public void Dispose() => Directory.Delete(this._racine, recursive: true);

    private JsonObject Fichier => JsonNode.Parse(File.ReadAllText(Path.Combine(this._racine, "claude", "s.json")))!.AsObject();

    private String Etat => this.Fichier["state"]!.GetValue<String>();

    private Double Date => this.Fichier["at"]!.GetValue<Double>();

    private Boolean Noter(String evenement, String? outil = null, String? agent = null, String? commande = null, String? message = null, Double? date = null, String? appel = null, String? serveur = null)
    {
        var charge = new JsonObject { ["session_id"] = "s" };
        if (appel is not null) { charge["tool_use_id"] = appel; }
        if (serveur is not null) { charge["mcp_server_name"] = serveur; }
        if (outil is not null) { charge["tool_name"] = outil; }
        if (agent is not null) { charge["agent_id"] = agent; }
        if (commande is not null) { charge["tool_input"] = new JsonObject { ["command"] = commande }; }
        if (message is not null) { charge["last_assistant_message"] = message; }
        return HookProgram.Noter("claude", evenement, charge, date ?? ++this._date, this._racine);
    }

    // A turn that has started background agents.
    private void Tour(params String[] agents)
    {
        this.Noter("UserPromptSubmit");
        foreach (var agent in agents)
        {
            HookProgram.Noter("claude", "PostToolUse", new JsonObject
            {
                ["session_id"] = "s", ["tool_name"] = "Agent", ["tool_use_id"] = "t-" + agent,
                ["tool_input"] = new JsonObject { ["run_in_background"] = true },
                ["tool_response"] = new JsonObject { ["isAsync"] = true, ["status"] = "async_launched", ["agentId"] = agent },
            }, ++this._date, this._racine);
        }
    }

    [Fact]
    public void Une_question_survit_au_travail_des_sous_agents()
    {
        this.Tour("a1");
        this.Noter("PreToolUse", "AskUserQuestion");
        var posee = this.Date;
        this.Noter("PreToolUse", "Read", "a1");
        this.Noter("PostToolUse", "Read", "a1");
        this.Noter("PostToolUseFailure", "Bash", "a1");
        this.Noter("SubagentStop", agent: "a1");
        Assert.Equal(("wait", posee), (this.Etat, this.Date)); // the same alert: one already looked at does not start again
        this.Noter("PostToolUse", "AskUserQuestion"); // answered
        Assert.Equal("run", this.Etat);
        Assert.Null(this.Fichier["pending"]);
    }

    [Fact]
    public void Une_question_de_fin_de_tour_survit_et_garde_sa_note()
    {
        this.Tour("a1");
        Assert.True(this.Noter("Stop", message: "Je publie ?"));
        this.Noter("PreToolUse", "Read", "a1");
        Assert.Equal("wait", this.Etat);
        this.Noter("SubagentStop", agent: "a1");
        Assert.Equal("wait", this.Etat);
        this.Noter("UserPromptSubmit"); // answered, or Claude resumes to read the report
        Assert.Equal("run", this.Etat);
    }

    [Theory]
    [InlineData("PostToolUse")]
    [InlineData("PostToolUseFailure")]
    public void Une_autorisation_de_la_conversation_ne_part_qu_avec_sa_reponse(String suite)
    {
        this.Tour("a1");
        this.Noter("PermissionRequest", "Bash", commande: "git push");
        this.Noter("Notification");
        this.Noter("PostToolUse", "Bash", "a1", "ls");
        Assert.Equal("perm", this.Etat);
        this.Noter(suite, "Bash", commande: "git push");
        Assert.Equal("run", this.Etat);
    }

    [Fact]
    public void L_autorisation_d_un_sous_agent_reste_apres_la_fin_du_tour_puis_part_avec_lui()
    {
        this.Tour("a1", "a2");
        this.Noter("PermissionRequest", "Bash", "a1", "git push");
        this.Noter("PostToolUse", "Read"); // Claude goes on
        this.Noter("PostToolUse", "Read", "a2");
        Assert.Equal("perm", this.Etat);
        Assert.False(this.Noter("Stop", message: "C'est lancé."));
        Assert.Equal("perm", this.Etat);
        this.Noter("UserPromptSubmit"); // another agent's report wakes Claude: a1 still waits
        Assert.Equal("perm", this.Etat);
        this.Noter("Stop", message: "Noté.");
        this.Noter("PostToolUse", "Bash", "a1", "git push"); // granted
        Assert.Equal("run", this.Etat);
        this.Noter("SubagentStop", agent: "a1");
        this.Noter("SubagentStop", agent: "a2");
        Assert.Equal("done", this.Etat);
    }

    [Fact]
    public void Un_sous_agent_arrete_emporte_sa_demande()
    {
        this.Tour("a1", "a2");
        this.Noter("PermissionRequest", "Bash", "a1", "git push");
        this.Noter("Stop", message: "C'est lancé.");
        this.Noter("SubagentStop", agent: "a1"); // refused: it ends without running its tool
        Assert.Equal("bg", this.Etat); // a2 still works
        this.Noter("SubagentStop", agent: "a2");
        Assert.Equal("done", this.Etat);
    }

    [Fact]
    public void Deux_demandes_la_seconde_reste_quand_la_premiere_est_repondue()
    {
        this.Tour("a1");
        this.Noter("PreToolUse", "AskUserQuestion");
        this.Noter("PermissionRequest", "Bash", "a1", "git push");
        Assert.Equal("perm", this.Etat);
        this.Noter("PostToolUse", "Bash", "a1", "git push");
        Assert.Equal("wait", this.Etat);
        this.Noter("PostToolUse", "AskUserQuestion");
        Assert.Equal("run", this.Etat);
    }

    // Tools of one batch run together: the answer to one, or a tool that needs none, leaves the others waiting.
    [Fact]
    public void Deux_autorisations_du_meme_lot_restent_chacune_jusqu_a_sa_reponse()
    {
        this.Tour();
        this.Noter("PermissionRequest", "WebFetch", commande: "u1");
        this.Noter("PermissionRequest", "WebFetch", commande: "u2");
        this.Noter("PostToolUse", "Read", commande: "x");
        this.Noter("PostToolUse", "WebFetch", commande: "u1");
        Assert.Equal("perm", this.Etat);
        this.Noter("PostToolUse", "WebFetch", commande: "u2");
        Assert.Equal("run", this.Etat);
    }

    [Fact]
    public void Une_question_reste_quand_un_outil_lance_avec_elle_finit()
    {
        this.Tour();
        this.Noter("PreToolUse", "AskUserQuestion", appel: "q1");
        this.Noter("PreToolUse", "Read", appel: "r1");
        this.Noter("PostToolUse", "Read", appel: "r1");
        Assert.Equal("wait", this.Etat);
        this.Noter("PostToolUse", "AskUserQuestion", appel: "q1");
        Assert.Equal("run", this.Etat);
    }

    // A refusal does not always send an event: the end of the batch closes what is left of its requester, and only that.
    [Fact]
    public void La_fin_du_lot_ferme_les_demandes_refusees_de_son_demandeur()
    {
        this.Tour("a1");
        this.Noter("PermissionRequest", "Bash", "a1", "git push");
        this.Noter("PermissionRequest", "Bash", commande: "git tag");
        this.Noter("PostToolBatch");
        Assert.Equal("perm", this.Etat);
        this.Noter("PostToolBatch", agent: "a1");
        Assert.Equal("run", this.Etat);
        Assert.Null(this.Fichier["pending"]);
    }

    // An agent resumed by a message, or started by a workflow, never went through the Agent tool.
    [Fact]
    public void Un_sous_agent_lance_autrement_garde_sa_demande_a_la_fin_du_tour()
    {
        this.Tour();
        this.Noter("PermissionRequest", "Bash", "w1", "git push");
        Assert.False(this.Noter("Stop", message: "Lancé."));
        Assert.Equal("perm", this.Etat);
        this.Noter("SubagentStop", agent: "w1");
        Assert.Equal("done", this.Etat);
    }

    [Fact]
    public void Une_demande_de_sous_agent_passe_la_nuit()
    {
        this.Tour("a1", "a2");
        this.Noter("Stop", message: "Lancé.");
        this.Noter("PermissionRequest", "Bash", "a1", "git push");
        var posee = this.Date;
        this._date += 9 * 3600; // background agents are otherwise forgotten after 2 h
        this.Noter("PostToolUse", "Read", "a2");
        this.Noter("SubagentStop", agent: "a2");
        this.Noter("UserPromptSubmit");
        this.Noter("Stop", message: "Noté.");
        Assert.Equal(("perm", posee), (this.Etat, this.Date));
    }

    [Fact]
    public void Un_sous_agent_arrete_par_Claude_emporte_sa_demande()
    {
        this.Tour("a1");
        this.Noter("PermissionRequest", "Bash", "a1", "git push");
        HookProgram.Noter("claude", "PostToolUse", new JsonObject
        {
            ["session_id"] = "s", ["tool_name"] = "TaskStop", ["tool_input"] = new JsonObject { ["task_id"] = "a1" },
        }, ++this._date, this._racine);
        Assert.Equal("run", this.Etat);
        Assert.True(this.Noter("Stop", message: "Arrêté."));
        Assert.Equal("done", this.Etat);
    }

    // The date tells whether the user has already looked: an older request shown again keeps its own.
    [Fact]
    public void Une_demande_deja_regardee_ne_se_rallume_pas()
    {
        this.Tour("a1", "a2");
        this.Noter("PermissionRequest", "Bash", "a1", "git push");
        var autorisation = this.Date;
        this.Noter("PreToolUse", "AskUserQuestion", appel: "q1"); // new: it calls, even behind a permission already seen
        var question = this.Date;
        Assert.True(question > autorisation);
        this.Noter("PostToolUse", "Read", "a2");
        Assert.Equal(("perm", question), (this.Etat, this.Date));
        this.Noter("PostToolUse", "AskUserQuestion", appel: "q1"); // the older one alone: its own date, not a new call
        Assert.Equal(("perm", autorisation), (this.Etat, this.Date));
    }

    private Boolean Fin(String evenement, String cle, JsonNode valeur) => HookProgram.Noter("claude", evenement,
        new JsonObject { ["session_id"] = "s", ["last_assistant_message"] = "Fini.", [cle] = valeur }, ++this._date, this._racine);

    // Real engine: the Stop button kills the background agents and sends no SubagentStop; refusing a permission and stopping
    // the turn leaves them alive.
    [Theory]
    [InlineData("stop", "repos")]
    [InlineData("permission_denied", "perm")]
    public void Le_bouton_Arreter_emporte_les_demandes_des_sous_agents_tues(String raison, String attendu)
    {
        this.Tour("a1");
        this.Noter("PermissionRequest", "Bash", "a1", "git push");
        this.Fin("Interrupt", "reason", raison);
        Assert.Equal(attendu, this.Etat);
    }

    // Claude killed (update, restart) while an agent waited, then the conversation resumed: the agent is gone, unannounced.
    [Fact]
    public void Un_sous_agent_mort_avec_Claude_ne_fait_pas_taire_les_fins_de_tour()
    {
        this.Tour("a1");
        this.Noter("PermissionRequest", "Bash", "a1", "git push");
        Assert.False(this.Fin("Stop", "background_tasks", new JsonArray(new JsonObject { ["type"] = "subagent", ["status"] = "running" })));
        Assert.Equal("perm", this.Etat);
        this.Noter("UserPromptSubmit");
        Assert.True(this.Fin("Stop", "background_tasks", new JsonArray(new JsonObject { ["type"] = "shell" })));
        Assert.Equal("done", this.Etat);
        Assert.Null(this.Fichier["pending"]);
    }

    [Fact]
    public void La_question_d_un_sous_agent_mort_ne_devient_pas_celle_de_la_fin_du_tour()
    {
        this.Tour("a1");
        this.Noter("PreToolUse", "AskUserQuestion", "a1", appel: "q1");
        this.Noter("UserPromptSubmit");
        this.Fin("Stop", "background_tasks", new JsonArray());
        Assert.Equal("done", this.Etat);
    }

    [Fact]
    public void La_fin_tardive_d_un_sous_agent_laisse_la_demande_d_un_autre()
    {
        this.Tour("a1");
        this.Noter("Stop", message: "Lancé.");
        this.Noter("PermissionRequest", "Bash", "w9", "git push");
        var fin = ++this._date;
        this.Noter("PreToolUse", "Read", "w8");
        this.Noter("PostToolUse", "Read", "w8");
        this.Noter("SubagentStop", agent: "a1", date: fin);
        Assert.Equal("perm", this.Etat);
    }

    [Fact]
    public void Un_formulaire_repondu_se_ferme_meme_ecrit_apres_la_fin_du_lot()
    {
        this.Tour("a1");
        this.Noter("Elicitation", serveur: "faux");
        var reponse = ++this._date;
        this.Noter("PostToolUse", "mcp__faux__demander", appel: "m1");
        this.Noter("PostToolBatch");
        this.Noter("ElicitationResult", serveur: "faux", date: reponse);
        Assert.Equal("run", this.Etat);
    }

    [Fact]
    public void La_boite_de_fin_garde_sa_question_meme_ecrite_dans_le_desordre()
    {
        this.Tour();
        var avant = ++this._date;
        var charge = new JsonObject { ["session_id"] = "s", ["tool_name"] = "mcp__ccd_turn__wrap_up", ["tool_input"] = new JsonObject { ["ask"] = "On y va ?" } };
        HookProgram.Noter("claude", "PostToolUse", (JsonObject)charge.DeepClone(), ++this._date, this._racine);
        HookProgram.Noter("claude", "PreToolUse", charge, avant, this._racine);
        this.Noter("PostToolUse", "Read"); // a tool of the same batch, then its end
        this.Noter("PostToolBatch");
        Assert.True(this.Noter("Stop", message: "Voilà."));
        Assert.Equal("wait", this.Etat);
    }

    // Real engine: AskUserQuestion also raises a PermissionRequest, and its answer changes its input.
    [Fact]
    public void Une_question_ne_laisse_pas_d_autorisation_derriere_elle()
    {
        this.Tour();
        this.Noter("PreToolUse", "AskUserQuestion", appel: "q1", commande: "?");
        this.Noter("PermissionRequest", "AskUserQuestion", commande: "?");
        Assert.Equal("wait", this.Etat);
        this.Noter("PostToolUse", "AskUserQuestion", appel: "q1", commande: "? oui");
        Assert.Equal("run", this.Etat);
    }

    [Fact]
    public void Une_demande_ecrite_apres_un_outil_du_meme_lot_compte_sauf_deja_repondue()
    {
        this.Tour();
        var demande = ++this._date;
        this.Noter("PreToolUse", "Read", appel: "r1");
        this.Noter("PermissionRequest", "Bash", commande: "git push", date: demande);
        Assert.Equal("perm", this.Etat);
        this.Noter("PostToolUse", "Bash", appel: "b1", commande: "git push");
        this.Noter("PermissionRequest", "Bash", commande: "git push", date: demande); // its answer is already in
        Assert.Equal("run", this.Etat);
        this.Noter("Stop", message: "Fini.");
        this.Noter("PreToolUse", "AskUserQuestion", appel: "q9", date: demande); // the turn is over
        Assert.Equal("done", this.Etat);
    }

    [Fact]
    public void Un_formulaire_MCP_reste_jusqu_a_son_resultat()
    {
        this.Tour("a1");
        this.Noter("PermissionRequest", "Bash", commande: "git push");
        this.Noter("Elicitation", serveur: "faux");
        this.Noter("PostToolUse", "Bash", commande: "git push");
        this.Noter("PostToolUse", "Read");
        this.Noter("PostToolBatch");
        Assert.Equal("wait", this.Etat);
        this.Noter("Stop", message: "Lancé."); // a background agent opened it
        Assert.Equal("wait", this.Etat);
        this.Noter("ElicitationResult", serveur: "faux");
        Assert.NotEqual("wait", this.Etat);
        this.Noter("SubagentStop", agent: "a1");
        Assert.NotEqual("wait", this.Etat);
        Assert.Null(this.Fichier["pending"]);
    }

    [Fact]
    public void Une_demande_d_agent_inconnu_apres_la_fin_du_tour_survit_au_message_suivant()
    {
        this.Tour();
        this.Noter("Stop", message: "Lancé.");
        this.Noter("PermissionRequest", "Bash", "w1", "git push");
        this.Noter("UserPromptSubmit");
        Assert.Equal("perm", this.Etat);
        this.Noter("Stop", message: "Noté.");
        Assert.Equal("perm", this.Etat);
    }

    [Fact]
    public void Un_sous_agent_compte_deux_heures_apres_son_dernier_signe_pas_son_lancement()
    {
        this.Tour("a1");
        this.Noter("Stop", message: "Lancé.");
        for (var i = 0; i < 3; i++)
        {
            this._date += 1.5 * 3600;
            this.Noter("PostToolUse", "Read", "a1");
        }

        this.Noter("UserPromptSubmit");
        Assert.False(this.Noter("Stop", message: "Noté."));
        Assert.Equal("bg", this.Etat);
    }

    // Several agents launched together: one call's PreToolUse written after its answer left a ghost for 2 h.
    [Fact]
    public void Un_lancement_ecrit_dans_le_desordre_ne_laisse_pas_de_fantome()
    {
        var avant = ++this._date;
        this.Tour("a1");
        HookProgram.Noter("claude", "PreToolUse", new JsonObject
        {
            ["session_id"] = "s", ["tool_name"] = "Agent", ["tool_use_id"] = "t-a1", ["tool_input"] = new JsonObject { ["run_in_background"] = true },
        }, avant, this._racine);
        this.Noter("SubagentStop", agent: "a1");
        Assert.True(this.Noter("Stop", message: "Fini."));
        Assert.Equal("done", this.Etat);
    }

    // Claude Code does not promise an agent_id on every event: the sub-agent's own tool, once run, still ends the request.
    [Fact]
    public void Une_autorisation_sans_agent_id_part_quand_l_outil_du_sous_agent_a_tourne()
    {
        this.Tour("a1");
        this.Noter("PermissionRequest", "Bash", commande: "git push");
        this.Noter("PostToolUse", "Bash", "a1", "git push");
        Assert.Equal("run", this.Etat);
        Assert.DoesNotContain("git push", this.Fichier.ToJsonString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("UserPromptSubmit", "run")]
    [InlineData("Interrupt", "repos")]
    [InlineData("SessionEnd", "end")]
    public void Un_nouveau_tour_un_arret_ou_la_fermeture_effacent_la_question(String evenement, String attendu)
    {
        this.Tour();
        this.Noter("PreToolUse", "AskUserQuestion");
        this.Noter(evenement);
        Assert.Equal(attendu, this.Etat);
        Assert.Null(this.Fichier["pending"]);
    }

    [Fact]
    public void Une_erreur_de_tour_survit_aux_sous_agents()
    {
        this.Tour("a1");
        this.Noter("StopFailure");
        this.Noter("PostToolUse", "Read", "a1");
        Assert.Equal("error", this.Etat);
    }

    // Hooks run in the background: a question can reach its file after a later event of another agent.
    [Fact]
    public void Une_demande_arrivee_en_retard_derriere_un_autre_agent_compte()
    {
        this.Tour("a1");
        var question = ++this._date;
        this.Noter("PostToolUse", "Read", "a1");
        this.Noter("PreToolUse", "AskUserQuestion", date: question);
        Assert.Equal("wait", this.Etat);

        // The same for the question that ends a turn, overtaken by a sub-agent's tool.
        this.Tour("a1");
        var fin = ++this._date;
        this.Noter("PreToolUse", "Read", "a1");
        Assert.True(this.Noter("Stop", message: "Je publie ?", date: fin));
        Assert.Equal("wait", this.Etat);
        this.Noter("PostToolUse", "Read", "a1");
        Assert.Equal("wait", this.Etat);
        this.Noter("UserPromptSubmit");
        question = ++this._date;
        this.Noter("PreToolUse", "AskUserQuestion");

        // But not behind a later event of the same requester: it has already gone on.
        this.Noter("PostToolUse", "AskUserQuestion");
        this.Noter("PreToolUse", "AskUserQuestion", date: question);
        Assert.Equal("run", this.Etat);
    }

    // One more tool event of a sub-agent, close to the last one, while another call holds the session's lock; its outcome.
    private String VerrouTenu(String evenement, String agent, Double date, String? commande = null)
    {
        var charge = new JsonObject { ["session_id"] = "s", ["agent_id"] = agent, ["tool_name"] = "Bash", ["tool_use_id"] = "b1", ["tool_input"] = new JsonObject { ["command"] = commande ?? "ls" } };
        using var tenu = HookProgram.PrendreVerrou(Path.Combine(this._racine, "claude", "s.lock"));
        Assert.NotNull(tenu);
        HookProgram.Noter("claude", evenement, charge, date, this._racine, out var raison);
        return raison;
    }

    // 28/12: some thirty sub-agents of one conversation waited for the same lock, and some events were lost after 8 seconds.
    [Fact]
    public void L_outil_d_un_sous_agent_qui_ne_change_rien_n_attend_pas_le_verrou()
    {
        this.Tour("a1", "a2");
        Assert.Equal("unchanged", this.VerrouTenu("PreToolUse", "a1", this._date + 0.5));
        Assert.Equal("unchanged", this.VerrouTenu("PreToolUse", "w1", this._date + 0.5)); // started by a workflow: not followed
        this.Noter("PostToolBatch", agent: "a1");
        Assert.Equal("unchanged", this.VerrouTenu("PostToolUse", "a1", this._date - 0.1)); // the end of its batch closed it already
        this.Noter("PermissionRequest", "Bash", "a2", "git push");
        var posee = this.Date;
        Assert.Equal("unchanged", this.VerrouTenu("PreToolUse", "a1", this._date + 30));
        Assert.Equal(("perm", posee), (this.Etat, this.Date));
    }

    [Fact]
    public void L_outil_d_un_sous_agent_qui_change_l_etat_est_toujours_note()
    {
        this.Tour("a1");
        this.Noter("Stop", message: "Lancé.");
        Assert.Equal("bg", this.Etat);
        this.Noter("PreToolUse", "Read", "a1", date: this._date += 0.1);
        Assert.Equal("run", this.Etat);
        this.Noter("PreToolUse", "Read", "a1", date: this._date += 3); // the key's date follows
        Assert.Equal(this._date, this.Date);

        // Its answer is noted: a permission written after it stays out, one still waiting goes out.
        var demande = this._date += 0.1;
        this.Noter("PostToolUse", "Bash", "a1", "git push", date: this._date += 0.1);
        this.Noter("PermissionRequest", "Bash", "a1", "git push", date: demande);
        Assert.Equal("run", this.Etat);
        this.Noter("PermissionRequest", "Bash", "a1", "git tag", date: this._date += 0.1);
        Assert.Equal("perm", this.Etat);
        this.Noter("PostToolUse", "Bash", "a1", "git tag", date: this._date += 0.1);
        Assert.Equal("run", this.Etat);

        // A permission overtaken by a tool that was not noted still calls.
        demande = this._date += 0.1;
        this.Noter("PreToolUse", "Read", "a1", date: this._date += 0.1);
        this.Noter("PermissionRequest", "Bash", "a1", "git push", date: demande);
        Assert.Equal("perm", this.Etat);
    }

    private static readonly String[] Lot = ["PreToolUse", "PostToolUse", "PostToolBatch"];

    // The real race: thirty sub-agents at once, a permission in the middle.
    [Fact]
    public async Task Trente_sous_agents_simultanes_ne_perdent_rien()
    {
        var agents = Enumerable.Range(0, 30).Select(i => $"a{i}").ToArray();
        this.Tour(agents);
        var debut = this._date;
        var occupes = 0;
        await Task.WhenAll(agents.Select((agent, n) => Task.Factory.StartNew(() =>
        {
            for (var i = 0; i < 3; i++)
            {
                foreach (var evenement in Lot)
                {
                    var charge = new JsonObject { ["session_id"] = "s", ["agent_id"] = agent, ["tool_name"] = "Read", ["tool_use_id"] = $"{agent}-{i}" };
                    HookProgram.Noter("claude", evenement, charge, debut + i * 0.1, this._racine, out var raison);
                    if (raison == "lock_busy") { Interlocked.Increment(ref occupes); }
                }

                if (n == 7 && i == 2)
                {
                    HookProgram.Noter("claude", "PermissionRequest", new JsonObject { ["session_id"] = "s", ["agent_id"] = "w1", ["tool_name"] = "Bash" }, debut + 0.2, this._racine);
                }
            }
        }, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default)));
        Assert.Equal((0, "perm"), (occupes, this.Etat));
    }
}
