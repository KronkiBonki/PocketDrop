using System;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace PocketDrop.Core
{
    /// <summary>
    /// Pairing with a 6-digit code, without ever sending the code: SPAKE2 over the RFC 3526 2048-bit group.
    /// <para>
    /// Both sides mix the code into a Diffie-Hellman exchange. They only end up with the same key when both used the
    /// same code. Someone watching (or sitting in the middle of) the connection learns nothing about the code, and each
    /// attempt lets an attacker test only one guess — so the PC allows only a few attempts per code.
    /// </para>
    /// The same math is in the Android app (Spake2.kt) and the web page (index.html); docs/PROTOCOL.md describes it.
    /// </summary>
    public static class Spake2
    {
        public const string Label = "PocketDrop-SPAKE2-v1";
        public const int ElementSize = 256;

        public static readonly BigInteger P = BigInteger.Parse(
            "00FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74020BBEA63B139B22514A08798E3404DDEF9519B3CD3A431B302B0A6DF25F14374FE1356D6D51C245E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7EDEE386BFB5A899FA5AE9F24117C4B1FE649286651ECE45B3DC2007CB8A163BF0598DA48361C55D39A69163FA8FD24CF5F83655D23DCA3AD961C62F356208552BB9ED529077096966D670C354E4ABC9804F1746C08CA18217C32905E462E36CE3BE39E772C180E86039B2783A2EC07A28FB5C55DF06F4C52C9DE2BCBF6955817183995497CEA956AE515D2261898FA051015728E5A8AACAA68FFFFFFFFFFFFFFFF",
            NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        public static readonly BigInteger Q = (P - 1) / 2;
        public static readonly BigInteger G = 2;
        public static readonly BigInteger M = HashToGroup("M");
        public static readonly BigInteger N = HashToGroup("N");

        /// <summary>The result of one side of the exchange.</summary>
        public sealed record Keys(byte[] Transcript, byte[] ServerConfirm, byte[] ClientConfirm, byte[] Secret);

        // ---- Encoding ------------------------------------------------------------------------

        public static byte[] ToBytes(BigInteger v)
        {
            var raw = v.ToByteArray(isUnsigned: true, isBigEndian: true);
            if (raw.Length > ElementSize) throw new ArgumentOutOfRangeException(nameof(v));
            var result = new byte[ElementSize];
            raw.CopyTo(result, ElementSize - raw.Length);
            return result;
        }

        public static BigInteger FromBytes(ReadOnlySpan<byte> b) => new(b, isUnsigned: true, isBigEndian: true);

        public static string ToHex(BigInteger v) => Convert.ToHexString(ToBytes(v)).ToLowerInvariant();

        /// <summary>Parses a group element sent by the other side; throws if it is not a valid element.</summary>
        public static BigInteger ParseElement(string? hex)
        {
            if (hex == null || hex.Length != ElementSize * 2) throw new InvalidDataException("Bad pairing message.");
            var v = FromBytes(Convert.FromHexString(hex));
            if (v <= 1 || v >= P - 1 || BigInteger.ModPow(v, Q, P) != BigInteger.One)
                throw new InvalidDataException("Bad pairing message.");
            return v;
        }

        // ---- Math -----------------------------------------------------------------------------

        private static BigInteger HashToGroup(string name)
        {
            var data = new byte[9 * 32];
            for (var i = 0; i < 9; i++)
                SHA256.HashData(Encoding.ASCII.GetBytes($"{Label}-{name}-{i}")).CopyTo(data, i * 32);
            var v = FromBytes(data) % P;
            return BigInteger.ModPow(v, 2, P);
        }

        public static BigInteger PasswordScalar(string code) =>
            FromBytes(SHA256.HashData(Encoding.UTF8.GetBytes("PocketDrop-code-v1:" + code))) % Q;

        /// <summary>A random secret exponent in [1, q).</summary>
        public static BigInteger RandomScalar()
        {
            while (true)
            {
                var v = FromBytes(RandomNumberGenerator.GetBytes(ElementSize + 8)) % Q;
                if (!v.IsZero) return v;
            }
        }

        /// <summary>The phone's message: X = g^x · M^w.</summary>
        public static BigInteger ClientMessage(BigInteger x, BigInteger w) =>
            BigInteger.ModPow(G, x, P) * BigInteger.ModPow(M, w, P) % P;

        /// <summary>The PC's message: Y = g^y · N^w.</summary>
        public static BigInteger ServerMessage(BigInteger y, BigInteger w) =>
            BigInteger.ModPow(G, y, P) * BigInteger.ModPow(N, w, P) % P;

        public static BigInteger ClientSharedKey(BigInteger x, BigInteger w, BigInteger serverMessage) =>
            BigInteger.ModPow(serverMessage * BigInteger.ModPow(N, Q - w, P) % P, x, P);

        public static BigInteger ServerSharedKey(BigInteger y, BigInteger w, BigInteger clientMessage) =>
            BigInteger.ModPow(clientMessage * BigInteger.ModPow(M, Q - w, P) % P, y, P);

        public static Keys DeriveKeys(string clientId, string serverId, BigInteger clientMessage, BigInteger serverMessage, BigInteger k, BigInteger w,
            string binding)
        {
            using var ms = new MemoryStream();
            void Put(byte[] b)
            {
                Span<byte> len = stackalloc byte[4];
                System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(len, b.Length);
                ms.Write(len);
                ms.Write(b);
            }
            Put(Encoding.ASCII.GetBytes(Label));
            Put(Encoding.UTF8.GetBytes(clientId));
            Put(Encoding.UTF8.GetBytes(serverId));
            Put(ToBytes(clientMessage));
            Put(ToBytes(serverMessage));
            Put(ToBytes(k));
            Put(ToBytes(w));
            var tt = SHA256.HashData(ms.ToArray());

            var bind = Encoding.UTF8.GetBytes(binding);
            return new Keys(
                tt,
                HMACSHA256.HashData(HMACSHA256.HashData(tt, "server-confirm"u8), bind),
                HMACSHA256.HashData(HMACSHA256.HashData(tt, "client-confirm"u8), bind),
                HMACSHA256.HashData(tt, "pairing-secret"u8));
        }

        // ---- After pairing: proving that both sides know the pairing secret ----------------------

        public static byte[] AuthProof(byte[] secret, string challenge, string binding) =>
            HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes($"PocketDrop-auth-v1|{challenge}|{binding}"));

        public static byte[] AuthServerProof(byte[] secret, string challenge, string binding, string clientProofHex) =>
            HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes($"PocketDrop-auth-server-v1|{challenge}|{binding}|{clientProofHex}"));

        /// <summary>Key for one browser session (see SecureWeb in WebServer).</summary>
        public static byte[] SessionKey(byte[] secret, byte[] clientNonce, byte[] serverNonce, string deviceId)
        {
            var label = "PocketDrop-session-v1|"u8;
            var id = Encoding.UTF8.GetBytes(deviceId);
            var msg = new byte[label.Length + clientNonce.Length + serverNonce.Length + id.Length];
            label.CopyTo(msg);
            clientNonce.CopyTo(msg, label.Length);
            serverNonce.CopyTo(msg, label.Length + clientNonce.Length);
            id.CopyTo(msg, label.Length + clientNonce.Length + serverNonce.Length);
            return HMACSHA256.HashData(secret, msg);
        }

        public static bool HexEquals(byte[] expected, string? givenHex)
        {
            if (givenHex == null || givenHex.Length != expected.Length * 2) return false;
            byte[] given;
            try { given = Convert.FromHexString(givenHex); }
            catch (FormatException) { return false; }
            return CryptographicOperations.FixedTimeEquals(expected, given);
        }

        public static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();
    }
}
