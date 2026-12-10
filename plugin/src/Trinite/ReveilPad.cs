#if NEXUS || DEBUG
namespace Loupedeck.TrinitePlugin
{
    using System;

    // Écran rallumé, pad resté noir (10/12/2026) : le service relancé la nuit pour garder le pad allumé (GarderAllume) avait
    // perdu le pad. Au réveil, le moteur redessinait ses touches pour un pad qui ne les demandait plus, sans rien voir, et le
    // pad est resté noir 1 h 30, jusqu'à une relance du service à la main. Le service ne demande que les images des touches
    // affichées, et chaque réveil en change (ciel de nuit → jour) : sans aucune demande d'image dans les Delai qui suivent
    // le réveil, le pad n'écoute plus et le service est relancé, une fois par réveil.
    internal sealed class ReveilPad
    {
        public const Double Delai = 10; // secondes : le pad redemande ses images en moins d'une seconde quand il est là

        private Double? _reveil; // instant du réveil (horloge du moteur), tant qu'aucune demande ne l'a suivi

        public void Reveiller(Double maintenant) => this._reveil = maintenant;

        public void Eteindre() => this._reveil = null;

        // Vrai une seule fois : écran rallumé depuis Delai sans aucune demande d'image du pad depuis.
        public Boolean Muet(Double maintenant, Double derniereDemande)
        {
            if (this._reveil is not { } reveil)
            {
                return false;
            }

            if (derniereDemande >= reveil)
            {
                this._reveil = null;
                return false;
            }

            if (maintenant - reveil < Delai)
            {
                return false;
            }

            this._reveil = null;
            return true;
        }
    }
}
#endif
