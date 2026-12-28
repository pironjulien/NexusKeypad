using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Loupedeck.TrinitePlugin;

namespace NexusKeypad.Tests;

// The phone away: each round (3 s) and the watcher (5 s) started "adb devices" then "adb mdns services", forever, which left
// about 250 connections in TIME_WAIT on port 5037 (2026-12-22). A made-up adb.exe, clock and adb server: nothing real.
public sealed class TelephoneAbsentTests : IDisposable
{
    private const String Serie = "ZX1TEST0001";
    private const String Adresse = "10.0.0.42:41111";

    private readonly ServeurAdb _serveur = new();
    private readonly String _note = Path.Combine(Path.GetTempPath(), $"nexuskeypad-wifi-{Guid.NewGuid():N}.json");
    private readonly List<String> _lances = [];
    private readonly List<Telephone> _telephones = [];
    private DateTime _maintenant = new(2026, 12, 22, 8, 0, 0, DateTimeKind.Utc);
    private String _appareils = "", _annonces = "";
    private Boolean _muet; // adb.exe times out
    private String? _enPanne; // the only command that fails
    private String? _joignable; // the only address "adb connect" reaches

    public TelephoneAbsentTests() => File.WriteAllText(this._note, $$"""{"serialno":"{{Serie}}","address":"{{Adresse}}"}""");

    public void Dispose()
    {
        this._telephones.ForEach(t => t.Dispose());
        this._serveur.Dispose();
        File.Delete(this._note);
    }

    private Telephone Creer(Int32? port)
    {
        var telephone = new Telephone
        {
            WifiNote = this._note,
            Maintenant = () => this._maintenant,
            Lancer = this.Adb,
            Suivi = new(port),
        };
        this._telephones.Add(telephone);
        return telephone;
    }

    private (Int32 Code, String Sortie) Adb(String exe, String arguments, Int32 delai)
    {
        this._lances.Add(arguments);
        if (this._muet || arguments == this._enPanne)
        {
            return (-1, "");
        }

        if (arguments == $"connect {this._joignable}")
        {
            this._appareils = $"{this._joignable}\tdevice\n";
        }

        return (0, arguments switch
        {
            "devices" => "List of devices attached\n" + this._appareils,
            "mdns services" => "List of discovered mdns services\n" + this._annonces,
            _ when arguments.EndsWith("getprop ro.serialno", StringComparison.Ordinal) => Serie + "\n",
            _ => "",
        });
    }

    // One hour of rounds, one every 3 s; the number of adb processes they started.
    private Int32 UneHeure(Telephone telephone)
    {
        this._lances.Clear();
        for (var i = 0; i < 1200; i++)
        {
            this._maintenant = this._maintenant.AddSeconds(3);
            Assert.Null(telephone.Connecter("adb"));
        }

        return this._lances.Count;
    }

    // Phone away, tracking open and its first signal used up.
    private Telephone Absent()
    {
        var telephone = this.Creer(this._serveur.Port);
        Assert.Null(telephone.Connecter("adb"));
        Attendre(() => telephone.Suivi.Actif, "tracking open");
        Assert.Null(telephone.Connecter("adb"));
        this._lances.Clear();
        return telephone;
    }

    // The signal crosses a real socket: rounds are played, the clock stopped, until it arrives.
    private static void Attendre(Func<Boolean> condition, String quoi) =>
        Assert.True(SpinWait.SpinUntil(() => { Thread.Sleep(5); return condition(); }, TimeSpan.FromSeconds(10)), quoi);

    [Fact]
    public void Sans_telephone_les_lancements_d_adb_restent_bornes()
    {
        // 2,400 and more before. Now one search per 2-minute pause: devices, mdns services, disconnect, connect, devices.
        var telephone = this.Absent();
        Assert.InRange(this.UneHeure(telephone), 1, 30 * 5 + 5);
        Assert.Equal(2, this._serveur.Liaisons);
    }

    [Fact]
    public void Sans_suivi_possible_la_recherche_est_espacee_a_15_s()
    {
        var telephone = this.Creer(port: null);
        Assert.Null(telephone.Connecter("adb"));
        Assert.InRange(this.UneHeure(telephone), 1, 240 * 2 + 30 * 3 + 5);
        this._appareils = $"{Serie}\tdevice\n";
        this._maintenant = this._maintenant.AddSeconds(15);
        Assert.Equal(Serie, telephone.Connecter("adb"));
    }

    [Fact]
    public void Un_adb_trop_ancien_pour_suivre_les_annonces_ne_passe_pas_pour_un_suivi()
    {
        this._serveur.Refuse = "host:track-mdns-services";
        var telephone = this.Creer(this._serveur.Port);
        Assert.Null(telephone.Connecter("adb"));
        Attendre(() => this._serveur.Liaisons == 2, "both requests sent");
        Assert.False(telephone.Suivi.Actif);
        this._appareils = $"{Serie}\tdevice\n";
        this._maintenant = this._maintenant.AddSeconds(15);
        Assert.Equal(Serie, telephone.Connecter("adb"));
    }

    [Fact]
    public void Un_telephone_rebranche_en_USB_est_repris_au_tour_suivant()
    {
        var telephone = this.Absent();
        Assert.Null(telephone.Connecter("adb"));
        Assert.Empty(this._lances);
        this._appareils = $"{Serie}\tdevice\n";
        this._serveur.Prevenir("host:track-devices");
        Attendre(() => telephone.Connecter("adb") == Serie, "the phone is back without waiting for the pause");
        Assert.Equal("devices", this._lances[0]);
    }

    [Fact]
    public void Un_nouveau_port_annonce_est_repris_au_tour_suivant_et_un_port_en_echec_une_seule_fois()
    {
        var telephone = this.Absent();
        String Annonce(Int32 port) => $"adb-{Serie}-abc123\t_adb-tls-connect._tcp\t10.0.0.42:{port}\n";

        // Announced but unreachable: tried once, even if adb signals changes again and again (2026-10-24: a link reopened
        // at each round showed a notification on the phone every 3 s).
        this._annonces = Annonce(42222);
        for (var i = 0; i < 5; i++)
        {
            var avant = this._lances.Count;
            this._serveur.Prevenir("host:track-mdns-services");
            Attendre(() => telephone.Connecter("adb") is null && this._lances.Count > avant, "a signal starts a search");
        }

        Assert.Single(this._lances, l => l == "connect 10.0.0.42:42222");
        Assert.DoesNotContain($"connect {Adresse}", this._lances);

        (this._annonces, this._joignable) = (Annonce(43333), "10.0.0.42:43333");
        this._serveur.Prevenir("host:track-mdns-services");
        Attendre(() => telephone.Connecter("adb") == this._joignable, "the new port is taken without waiting for the pause");
        this._lances.Clear();
        Assert.Equal(this._joignable, telephone.Connecter("adb"));
        Assert.DoesNotContain(this._lances, l => l.Contains("connect", StringComparison.Ordinal));
    }

    [Fact]
    public void Un_adb_qui_ne_repond_pas_n_est_pas_un_telephone_absent()
    {
        // A timeout under load while the phone is there: no signal will come, since nothing changed.
        var telephone = this.Absent();
        this._muet = true;
        this._maintenant = this._maintenant.AddMinutes(2);
        Assert.Null(telephone.Connecter("adb"));
        (this._muet, this._appareils) = (false, $"{Serie}\tdevice\n");
        this._maintenant = this._maintenant.AddSeconds(15);
        Assert.Equal(Serie, telephone.Connecter("adb"));
    }

    [Fact]
    public void Une_photo_annoncee_apres_un_adb_muet_est_cherchee_aussitot_si_la_veille_ecoute()
    {
        // One "adb devices" times out while the phone is linked: its next photo came 30 s late, at the safety net.
        var telephone = this.Absent();
        (telephone._ecoute, this._muet) = (true, true);
        this._maintenant = this._maintenant.AddMinutes(2);
        Assert.Null(telephone.Connecter("adb"));
        (this._muet, this._appareils) = (false, $"{Serie}\tdevice\n");
        Assert.Equal(Serie, telephone.Connecter("adb"));
    }

    [Fact]
    public void Des_annonces_illisibles_ne_font_pas_perdre_le_nouveau_port()
    {
        // The signal of the new port is used up by a search whose "adb mdns services" fails: no other signal will come.
        var telephone = this.Absent();
        const String nouvelle = "10.0.0.42:44444";
        (this._annonces, this._joignable, this._enPanne) = ($"adb-{Serie}-abc123\t_adb-tls-connect._tcp\t{nouvelle}\n", nouvelle, "mdns services");
        this._serveur.Prevenir("host:track-mdns-services");
        Attendre(() => telephone.Connecter("adb") is null && this._lances.Contains("mdns services"), "the signal starts a search");
        this._enPanne = null;
        this._maintenant = this._maintenant.AddSeconds(15);
        Assert.Equal(nouvelle, telephone.Connecter("adb"));
    }

    [Fact]
    public void Un_serveur_adb_redemarre_est_suivi_de_nouveau()
    {
        var telephone = this.Absent();
        this._serveur.Couper();
        Attendre(() => !telephone.Suivi.Actif, "tracking lost");
        this._maintenant = this._maintenant.AddSeconds(15);
        Assert.Null(telephone.Connecter("adb"));
        Attendre(() => telephone.Suivi.Actif, "tracking open again");
    }

    [Fact]
    public void Une_nouvelle_note_de_nexus_android_relance_la_recherche()
    {
        var telephone = this.Absent();
        this._appareils = "USB-OTHER\tdevice\n";
        File.WriteAllText(this._note, """{"serialno":"USB-OTHER"}""");
        Assert.Equal("USB-OTHER", telephone.Connecter("adb"));
    }

    [Fact]
    public void Un_autre_telephone_note_n_est_pas_confondu_avec_l_ancien_encore_joignable()
    {
        // The link recognized for the phone noted before stayed accepted: the key showed the wrong phone's photos.
        var telephone = this.Creer(port: null);
        this._appareils = "10.0.0.42:45555\tdevice\n";
        Assert.Equal("10.0.0.42:45555", telephone.Connecter("adb"));
        File.WriteAllText(this._note, """{"serialno":"ZX1TEST0002"}""");
        Assert.Null(telephone.Connecter("adb"));
    }

    [Theory]
    [InlineData(null, null, null, 5037)]
    [InlineData(null, null, "5038", 5038)]
    [InlineData(null, null, "x", null)]
    [InlineData("tcp:10.0.0.9:5037", null, null, null)]
    [InlineData(null, "10.0.0.9", null, null)]
    public void Seul_le_serveur_adb_de_ce_PC_est_suivi(String? socket, String? adresse, String? port, Int32? attendu) =>
        Assert.Equal(attendu, SuiviAdb.Port(socket, adresse, port));

    // The adb server's tracking requests, on a free loopback port.
    private sealed class ServeurAdb : IDisposable
    {
        private readonly TcpListener _ecoute = new(IPAddress.Loopback, 0);
        private readonly ConcurrentDictionary<String, TcpClient> _liaisons = new();
        private Int32 _nombre;

        public ServeurAdb()
        {
            this._ecoute.Start();
            _ = this.Servir();
        }

        public Int32 Port => ((IPEndPoint)this._ecoute.LocalEndpoint).Port;

        public Int32 Liaisons => Volatile.Read(ref this._nombre);

        public String? Refuse { get; set; }

        private async Task Servir()
        {
            try
            {
                while (true)
                {
                    var liaison = await this._ecoute.AcceptTcpClientAsync();
                    var flux = liaison.GetStream();
                    var taille = new Byte[4];
                    await flux.ReadExactlyAsync(taille);
                    var demande = new Byte[Convert.ToInt32(Encoding.ASCII.GetString(taille), 16)];
                    await flux.ReadExactlyAsync(demande);
                    var nom = Encoding.ASCII.GetString(demande);
                    if (nom == this.Refuse)
                    {
                        await flux.WriteAsync("FAIL0014unknown host service"u8.ToArray());
                        liaison.Dispose();
                    }
                    else
                    {
                        this._liaisons[nom] = liaison;
                        await flux.WriteAsync("OKAY"u8.ToArray());
                    }

                    Interlocked.Increment(ref this._nombre);
                }
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or IOException)
            {
                // test finished
            }
        }

        public void Prevenir(String demande) => this._liaisons[demande].GetStream().Write("0000"u8);

        public void Couper()
        {
            foreach (var liaison in this._liaisons.Values)
            {
                liaison.Dispose();
            }
        }

        public void Dispose()
        {
            this._ecoute.Stop();
            this.Couper();
        }
    }
}
