namespace Loupedeck.TrinitePlugin
{
    using System;
    using System.IO;
    using System.Net;
    using System.Net.Sockets;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;

    // Le serveur adb du PC prévient lui-même d'un changement (appareil branché, débranché, autorisé ; annonce mDNS d'un
    // téléphone) sur deux liaisons gardées ouvertes, sans processus. Leur contenu n'est pas lu : il ne dit que « regarde
    // maintenant », et adb.exe donne le reste. Rien n'est envoyé au téléphone.
    internal sealed class SuiviAdb(Int32? port) : IDisposable
    {
        private readonly CancellationTokenSource _fin = new();
        private Int32 _ouvert;
        private Int32 _change;
        private volatile Boolean _actif;

        // Vrai tant que les deux liaisons sont ouvertes : une absence de changement est alors sûre.
        public Boolean Actif => this._actif;

        // Un changement depuis le dernier appel ?
        public Boolean Change() => Interlocked.Exchange(ref this._change, 0) == 1;

        // Port du serveur qu'adb.exe utiliserait ; null s'il est désigné autrement (autre PC, autre sorte de liaison).
        public static Int32? Port(String? socket, String? adresse, String? port) =>
            !String.IsNullOrEmpty(socket) || !String.IsNullOrEmpty(adresse) ? null
            : String.IsNullOrEmpty(port) ? 5037
            : UInt16.TryParse(port, out var numero) ? numero : null;

        // Rend la main aussitôt ; sans effet si le suivi est déjà ouvert.
        public void Ouvrir()
        {
            if (port is { } numero && !this._fin.IsCancellationRequested && Interlocked.Exchange(ref this._ouvert, 1) == 0)
            {
                _ = Task.Run(() => this.Suivre(numero));
            }
        }

        private async Task Suivre(Int32 numero)
        {
            try
            {
                using TcpClient appareils = new(AddressFamily.InterNetwork), annonces = new(AddressFamily.InterNetwork);
                await this.Demander(appareils, numero, "host:track-devices").ConfigureAwait(false);
                await this.Demander(annonces, numero, "host:track-mdns-services").ConfigureAwait(false);
                Volatile.Write(ref this._change, 1); // ce qui a changé avant l'ouverture
                this._actif = true;
                await (await Task.WhenAny(this.Lire(appareils), this.Lire(annonces)).ConfigureAwait(false)).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or SocketException or OperationCanceledException)
            {
                // serveur arrêté, ou adb trop ancien pour suivre les annonces : Telephone regarde de lui-même
            }
            finally
            {
                this._actif = false;
                Volatile.Write(ref this._ouvert, 0);
            }
        }

        private async Task Demander(TcpClient liaison, Int32 numero, String demande)
        {
            await liaison.ConnectAsync(IPAddress.Loopback, numero, this._fin.Token).ConfigureAwait(false);
            var flux = liaison.GetStream();
            await flux.WriteAsync(Encoding.ASCII.GetBytes($"{demande.Length:x4}{demande}"), this._fin.Token).ConfigureAwait(false);
            var reponse = new Byte[4];
            await flux.ReadExactlyAsync(reponse, this._fin.Token).ConfigureAwait(false);
            if (Encoding.ASCII.GetString(reponse) != "OKAY")
            {
                throw new IOException($"adb refuse {demande}.");
            }
        }

        private async Task Lire(TcpClient liaison)
        {
            try
            {
                var tampon = new Byte[4096];
                while (await liaison.GetStream().ReadAsync(tampon, this._fin.Token).ConfigureAwait(false) > 0)
                {
                    Volatile.Write(ref this._change, 1);
                }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
            {
                // serveur arrêté, ou l'autre liaison perdue
            }
        }

        public void Dispose() => this._fin.Cancel(); // pas détruit : le suivi peut encore lire son jeton
    }
}
