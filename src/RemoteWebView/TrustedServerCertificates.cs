using System;
using System.Collections.Concurrent;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace PeakSWC.RemoteWebView
{
    /// <summary>
    /// Server certificates this process trusts beyond what the system trusts, by SHA-256 hash: an embedded relay's own self-signed
    /// certificate (EmbeddedRemoteWebViewServer.CertificateHash). The native gRPC client and its health check accept them, and so does
    /// the WebView2 of a RemoteBlazorWebView window (for a page that frames the embedded relay).
    /// </summary>
    public static class TrustedServerCertificates
    {
        private static readonly ConcurrentDictionary<string, byte> hashes = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Trust the certificate with this SHA-256 hash (hex). Null or blank does nothing.</summary>
        public static void Add(string? sha256Hash)
        {
            if (!string.IsNullOrWhiteSpace(sha256Hash)) hashes[sha256Hash.Trim()] = 0;
        }

        public static void Remove(string? sha256Hash)
        {
            if (!string.IsNullOrWhiteSpace(sha256Hash)) hashes.TryRemove(sha256Hash.Trim(), out _);
        }

        /// <summary>True for a certificate added with <see cref="Add"/>.</summary>
        public static bool Contains(X509Certificate? certificate) =>
            certificate != null && !hashes.IsEmpty && hashes.ContainsKey(certificate.GetCertHashString(HashAlgorithmName.SHA256));

        /// <summary>Accepts what the system trusts, and the added certificates.</summary>
        public static bool Validate(object? sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors) =>
            errors == SslPolicyErrors.None || Contains(certificate);
    }
}
