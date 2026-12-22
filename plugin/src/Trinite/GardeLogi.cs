#if NEXUS || DEBUG
namespace Loupedeck.TrinitePlugin
{
    using System;
    using System.Globalization;
    using System.IO;

    // Quand relancer le service Logi qui garde le pad allumé écran éteint (édition NexusKeypad, Moteur.GarderAllume) :
    // seulement quand Windows a annoncé l'écran allumé puis éteint à ce plugin. Un état deviné par l'inactivité ne compte
    // pas, ni un écran déjà éteint au chargement (le service vient alors d'être relancé). Au plus une relance toutes les 75 s,
    // notée dans un fichier : la limite tenait en mémoire et repartait de zéro avec chaque service relancé (8 relances en
    // 3 min le 27/11).
    internal sealed class GardeLogi(String fichier, Func<DateTime> maintenant)
    {
        // Plus que la durée d'une relance (3 s, l'arrêt, puis 60 s de surveillance, hook\GarderAllume.cs) : lancée pendant
        // la précédente, la suivante s'arrêtait aussitôt.
        public static readonly TimeSpan Intervalle = TimeSpan.FromSeconds(75);

        // %LOCALAPPDATA%\NexusKeypad\logi-garde.txt : l'heure UTC de la dernière relance.
        public static String Defaut => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexusKeypad", "logi-garde.txt");

        private Boolean _vuAllume; // Windows a annoncé l'écran allumé depuis la dernière extinction vue
        private Boolean _reportee; // extinction trop proche de la relance d'avant : la sienne attend son tour

        // Chaque lecture de l'écran : connu = annoncé par Windows. Vrai quand le service doit être relancé maintenant.
        public Boolean Relancer(Boolean connu, Boolean eteint)
        {
            if (!connu)
            {
                return false;
            }

            if (!eteint)
            {
                this._vuAllume = true;
                this._reportee = false;
                return false;
            }

            if (!this._vuAllume)
            {
                return false;
            }

            var temps = maintenant();
            if (this.Derniere() is { } derniere && temps - derniere >= TimeSpan.Zero && temps - derniere < Intervalle)
            {
                if (!this._reportee)
                {
                    this._reportee = true;
                    PluginLog.Info("écran éteint : service Logi relancé à l'instant, nouvelle relance dans la minute si l'écran reste éteint");
                }

                return false; // abandonnée, elle laissait le pad éteint jusqu'au retour de l'utilisateur
            }

            this._vuAllume = false;
            this._reportee = false;
            this.Noter();
            return true;
        }

        // Heure d'une relance, quelle que soit sa raison : celle d'un pad resté muet au réveil (ReveilPad) occupe la même
        // place, et une extinction juste après la croyait finie.
        public void Noter()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(fichier)!);
                File.WriteAllText(fichier, maintenant().ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            }
            catch (Exception e)
            {
                PluginLog.Warning(e, "service Logi : heure de la relance non notée");
            }
        }

        private DateTime? Derniere()
        {
            try
            {
                return File.Exists(fichier) && DateTime.TryParse(File.ReadAllText(fichier).Trim(), CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var lu) ? lu : null;
            }
            catch (Exception)
            {
                return null; // illisible : comme jamais relancé
            }
        }
    }
}
#endif
