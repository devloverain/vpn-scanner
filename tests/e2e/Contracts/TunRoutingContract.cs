using System;
using System.IO;
using System.Security.Principal;

namespace VpnScanner.Tests.E2E.Contracts;

public static class TunRoutingContract
{
    public static bool IsRunningAsAdmin()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static bool VerifyWintunDriver(string candidatePath, out string error)
    {
        error = string.Empty;
        if (!File.Exists(candidatePath))
        {
            error = $"Wintun driver binary not found at '{candidatePath}'";
            return false;
        }

        try
        {
            using var stream = File.OpenRead(candidatePath);
            using var reader = new BinaryReader(stream);

            // Verify MZ header
            if (reader.ReadUInt16() != 0x5A4D)
            {
                error = "File is not a valid PE binary (missing MZ header)";
                return false;
            }

            stream.Seek(0x3C, SeekOrigin.Begin);
            int peOffset = reader.ReadInt32();

            stream.Seek(peOffset, SeekOrigin.Begin);
            if (reader.ReadUInt32() != 0x00004550) // "PE\0\0"
            {
                error = "File is not a valid PE binary (missing PE signature)";
                return false;
            }

            // Machine type: 0x8664 is AMD64 (x64)
            ushort machine = reader.ReadUInt16();
            if (machine != 0x8664)
            {
                error = $"Wintun binary is not x64 architecture (Machine ID: 0x{machine:X4})";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = $"Exception validating Wintun PE: {ex.Message}";
            return false;
        }
    }
}
