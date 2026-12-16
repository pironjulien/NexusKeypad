namespace Loupedeck.TrinitePlugin
{
    using System;

    // Libellés des boutons de dictée lus par UI Automation (Antigravity). Codex n'est plus lu par sa page : sa dictée passe
    // par sa touche officielle (Gestes.DicterCodex).
    public static class Js
    {
        // Antigravity : son mémo vocal.
        public static readonly String[] MicroAntigravity = ["Record voice memo"];

        // Une dictée en cours : son bouton d'arrêt (mémo vocal d'Antigravity). Le texte dicté reste dans le champ, sans envoi.
        public static readonly String[] Arrets = ["Stop recording"];
    }
}
