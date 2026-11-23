#nullable enable

using System;
using System.IO;
using System.Security.Cryptography;

namespace DnsServerCore.Api;

/// <summary>The PKCS #12 files the DNS listeners and the console load their certificates from.</summary>
internal static class CertificateFiles
{
    public const string PathMessage = "Enter the path of a .pfx or .p12 file, of at most 255 characters.";

    public static bool HasExtension(string path)
    {
        string extension = Path.GetExtension(path);
        return extension.Equals(".pfx", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".p12", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Runs <paramref name="load"/> on the file at <paramref name="absolutePath"/>, or says in our words why it
    /// didn't load. A failed load changes nothing.
    /// </summary>
    public static string? Load(string absolutePath, Action load) =>
        File.Exists(absolutePath) ? Open(load) : "No file is at this path.";

    /// <summary>Runs <paramref name="load"/>, or says in our words why the certificate didn't load.</summary>
    public static string? Open(Action load)
    {
        try
        {
            load();
            return null;
        }
        catch (CryptographicException)
        {
            return "The file didn't open. Check that it's a PKCS #12 file and the password is right.";
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return "Porter couldn't load a certificate with a private key from this file.";
        }
    }
}
