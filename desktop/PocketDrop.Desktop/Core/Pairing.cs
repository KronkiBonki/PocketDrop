using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace PocketDrop.Core
{
    /// <summary>A phone (app or browser) that was paired with this PC.</summary>
    public sealed class PairedDevice
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        /// <summary>"app" (Android app) or "browser".</summary>
        public string Kind { get; set; } = "app";
        /// <summary>The 32-byte pairing secret, base64. Never leaves this PC; the phone has its own copy.</summary>
        public string Secret { get; set; } = "";
        public DateTime PairedUtc { get; set; }
        public DateTime? LastSeenUtc { get; set; }

        public byte[] SecretBytes => Convert.FromBase64String(Secret);
    }

    /// <summary>
    /// Pairing: the "Pair a phone" button shows a 6-digit code for <see cref="CodeLifetime"/>. A phone that types it in
    /// becomes a paired device and may send files from then on. Every other phone is refused before anything is shown.
    /// </summary>
    public sealed class PairingService
    {
        public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(2);
        /// <summary>Wrong codes allowed before the code stops working (each try is one guess out of a million).</summary>
        public const int MaxAttempts = 3;

        private readonly object _gate = new();
        private readonly string _path;
        private List<PairedDevice> _devices;
        private string? _code;
        private DateTime _expiresUtc;
        private int _attempts;

        public PairingService(string? path = null)
        {
            _path = path ?? Path.Combine(Settings.ConfigDir, "devices.json");
            _devices = Load(_path);
        }

        /// <summary>The list changed or pairing started/stopped.</summary>
        public event Action? Changed;
        /// <summary>A phone was just paired (name).</summary>
        public event Action<PairedDevice>? Paired;
        /// <summary>A phone was removed (id).</summary>
        public event Action<string>? Unpaired;

        public IReadOnlyList<PairedDevice> Devices { get { lock (_gate) return _devices.ToList(); } }

        /// <summary>The code to show while pairing is open, otherwise null.</summary>
        public string? ActiveCode
        {
            get
            {
                lock (_gate) return _code != null && DateTime.UtcNow < _expiresUtc ? _code : null;
            }
        }

        public DateTime ExpiresUtc { get { lock (_gate) return _expiresUtc; } }

        /// <summary>Opens pairing with a new random code.</summary>
        public string Start()
        {
            var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
            lock (_gate)
            {
                _code = code;
                _expiresUtc = DateTime.UtcNow + CodeLifetime;
                _attempts = 0;
            }
            Log.Info("Pairing opened");
            Changed?.Invoke();
            return code;
        }

        public void Stop()
        {
            lock (_gate) _code = null;
            Changed?.Invoke();
        }

        /// <summary>For tests: open pairing with a known code.</summary>
        internal void StartWithCode(string code)
        {
            lock (_gate)
            {
                _code = code;
                _expiresUtc = DateTime.UtcNow + CodeLifetime;
                _attempts = 0;
            }
        }

        public PairedDevice? Find(string? id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            lock (_gate) return _devices.FirstOrDefault(d => d.Id == id);
        }

        public void Remove(string id)
        {
            lock (_gate) _devices.RemoveAll(d => d.Id == id);
            Save();
            Log.Info($"Unpaired {id}");
            Changed?.Invoke();
            Unpaired?.Invoke(id);
        }

        public void Touch(PairedDevice device)
        {
            lock (_gate) device.LastSeenUtc = DateTime.UtcNow;
        }

        /// <summary>
        /// The first half of pairing on the PC: checks that pairing is open and counts the attempt.
        /// </summary>
        /// <returns>null and a reason ("not_pairing", "too_many") when the phone may not pair now.</returns>
        public ServerHandshake? Begin(string clientId, string clientName, string kind, string clientMessageHex, string serverId,
            string binding, out string? reason)
        {
            reason = null;
            string? code = null;
            lock (_gate)
            {
                if (_code == null || DateTime.UtcNow >= _expiresUtc) reason = "not_pairing";
                else if (++_attempts > MaxAttempts)
                {
                    _code = null; // too many wrong codes: the person at the PC has to start again
                    reason = "too_many";
                }
                else code = _code;
            }
            if (code == null)
            {
                if (reason == "too_many")
                {
                    Log.Info("Pairing closed after too many attempts");
                    Changed?.Invoke();
                }
                return null;
            }

            var x = Spake2.ParseElement(clientMessageHex);
            var w = Spake2.PasswordScalar(code);
            var y = Spake2.RandomScalar();
            var serverMessage = Spake2.ServerMessage(y, w);
            var k = Spake2.ServerSharedKey(y, w, x);
            var keys = Spake2.DeriveKeys(clientId, serverId, x, serverMessage, k, w, binding);
            return new ServerHandshake(this, clientId, Trim(clientName), kind, Spake2.ToHex(serverMessage), keys);
        }

        private static string Trim(string? name)
        {
            name = string.IsNullOrWhiteSpace(name) ? "Phone" : name.Trim();
            return name.Length > 60 ? name[..60] : name;
        }

        internal PairedDevice Complete(ServerHandshake h)
        {
            var device = new PairedDevice
            {
                Id = h.ClientId,
                Name = h.ClientName,
                Kind = h.Kind,
                Secret = Convert.ToBase64String(h.Keys.Secret),
                PairedUtc = DateTime.UtcNow,
                LastSeenUtc = DateTime.UtcNow,
            };
            lock (_gate)
            {
                _devices.RemoveAll(d => d.Id == device.Id);
                _devices.Add(device);
                _code = null; // one code, one phone
            }
            Save();
            Log.Info($"Paired {device.Kind} \"{device.Name}\" ({device.Id})");
            Changed?.Invoke();
            Paired?.Invoke(device);
            return device;
        }

        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

        private static List<PairedDevice> Load(string path)
        {
            try
            {
                if (File.Exists(path))
                    return JsonSerializer.Deserialize<List<PairedDevice>>(File.ReadAllText(path)) ?? new List<PairedDevice>();
            }
            catch (Exception ex)
            {
                Log.Error("Could not read the paired devices", ex);
            }
            return new List<PairedDevice>();
        }

        private void Save()
        {
            try
            {
                List<PairedDevice> copy;
                lock (_gate) copy = _devices.ToList();
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                var tmp = _path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(copy, JsonOptions));
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                File.Move(tmp, _path, overwrite: true);
            }
            catch (Exception ex)
            {
                Log.Error("Could not save the paired devices", ex);
            }
        }
    }

    /// <summary>One pairing attempt in progress on the PC.</summary>
    public sealed class ServerHandshake
    {
        private readonly PairingService _owner;

        internal ServerHandshake(PairingService owner, string clientId, string clientName, string kind, string serverMessageHex,
            Spake2.Keys keys)
        {
            _owner = owner;
            ClientId = clientId;
            ClientName = clientName;
            Kind = kind;
            ServerMessageHex = serverMessageHex;
            Keys = keys;
        }

        public string ClientId { get; }
        public string ClientName { get; }
        public string Kind { get; }
        public string ServerMessageHex { get; }
        public Spake2.Keys Keys { get; }
        public string ServerConfirmHex => Spake2.Hex(Keys.ServerConfirm);

        /// <summary>Checks the phone's confirmation. Right code: the phone is saved as paired.</summary>
        public PairedDevice? Finish(string? clientConfirmHex)
        {
            if (!Spake2.HexEquals(Keys.ClientConfirm, clientConfirmHex))
            {
                Log.Info($"Pairing failed for \"{ClientName}\": wrong code");
                return null;
            }
            return _owner.Complete(this);
        }
    }
}
