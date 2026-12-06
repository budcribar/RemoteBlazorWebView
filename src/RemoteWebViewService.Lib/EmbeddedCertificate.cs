using System;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace PeakSWC.RemoteWebView
{
    /// <summary>
    /// The self-signed certificate an embedded server makes for itself (<see cref="RemoteWebViewServer.StartAsync(RemoteWebViewServerOptions, System.Threading.CancellationToken)"/>):
    /// a fresh key each start, for the loopback address it listens on and localhost. Nothing trusts it by default, so no other program
    /// can pass for the server: its clients accept it by hash (<see cref="EmbeddedRemoteWebViewServer.CertificateHash"/>).
    /// </summary>
    internal static class EmbeddedCertificate
    {
        public static X509Certificate2 Create(IPAddress address)
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=RemoteWebView embedded server", key, HashAlgorithmName.SHA256);
            var names = new SubjectAlternativeNameBuilder();
            names.AddIpAddress(address);
            if (!address.Equals(IPAddress.Loopback)) names.AddIpAddress(IPAddress.Loopback);
            names.AddDnsName("localhost");
            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false)); // server authentication

            var now = DateTimeOffset.UtcNow;
            using var created = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(1));
            // Re-imported so SslStream can use the private key on every platform (Windows' TLS can't use an ephemeral key).
            return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pkcs12), null);
        }
    }
}
