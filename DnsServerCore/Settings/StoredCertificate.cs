#nullable enable

using System;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using DnsServerCore.Data;

namespace DnsServerCore.Settings;

/// <summary>
/// A PKCS #12 certificate as porter.db keeps it: the bytes of the file a setting named, read once, or of one Porter
/// made, so a start doesn't need the file.
/// </summary>
/// <param name="SourceModifiedAt">When the file last changed as of that read, or null for one Porter made.</param>
internal sealed record StoredCertificate(byte[] Pkcs12, DateTimeOffset? SourceModifiedAt)
{
    /// <summary>Reads a .pfx or .p12 file.</summary>
    /// <param name="name">What the certificate is for, such as "DNS Server TLS certificate", for the messages.</param>
    /// <exception cref="ArgumentException">No file is there, or its name doesn't end in .pfx or .p12.</exception>
    /// <exception cref="IOException">The file couldn't be read.</exception>
    public static StoredCertificate ReadFile(string absolutePath, string name)
    {
        FileInfo file = new(absolutePath);

        if (!file.Exists)
            throw new ArgumentException(name + " file does not exists: " + absolutePath);

        string extension = Path.GetExtension(absolutePath);
        if (!extension.Equals(".pfx", StringComparison.OrdinalIgnoreCase)
            && !extension.Equals(".p12", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                name + " file must be PKCS #12 formatted with .pfx or .p12 extension: " + absolutePath
            );
        }

        DateTimeOffset modifiedAt = StoredTime.From(file.LastWriteTimeUtc);
        return new StoredCertificate(File.ReadAllBytes(absolutePath), modifiedAt);
    }

    /// <summary>Whether this is the file as it is now, to the millisecond porter.db keeps.</summary>
    public bool CameFrom(FileInfo file) =>
        SourceModifiedAt?.ToUnixTimeMilliseconds() == StoredTime.From(file.LastWriteTimeUtc).ToUnixTimeMilliseconds();

    /// <summary>Opens the certificates and finds the one with a private key, which a server presents.</summary>
    /// <exception cref="CryptographicException">The bytes aren't PKCS #12, or the password is wrong.</exception>
    /// <exception cref="ArgumentException">No certificate in it has a private key.</exception>
    public X509Certificate2Collection Open(string? password, string name, out X509Certificate2 serverCertificate)
    {
        X509Certificate2Collection collection =
            X509CertificateLoader.LoadPkcs12Collection(Pkcs12, password, X509KeyStorageFlags.PersistKeySet);

        foreach (X509Certificate2 certificate in collection)
        {
            if (certificate.HasPrivateKey)
            {
                serverCertificate = certificate;
                return collection;
            }
        }

        throw new ArgumentException(name + " file must contain a certificate with private key.");
    }
}
