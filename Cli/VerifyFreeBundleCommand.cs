/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Data.Services.Licensing.Crypto;

namespace SQLTriage.Cli;

/// <summary>
/// <c>SQLTriage.exe --verify-free-bundle &lt;path&gt;</c> (lane bundle-licence-hardening M3). INVARIANT: no zip leaves the
/// box (client kit, community release, deploy) unless its free-bundle.dat opens through BundleEnvelope.TryOpenVerified
/// with the PRODUCTION key set (keys = null) and unpacks at THIS app's FreeBundleCodec.Generation. The check lives in the
/// app so it uses the app's own verifier, compiled key set and generation; the ship scripts call it (meta
/// tools/workflows/release-run.sh, meta tools/deploy/stage-this-pc.sh; dev publish-release.ps1 called it too and is retired for
/// every profile since 2026-12-02: the Community binary comes from meta tools/release/New-ReleaseKit.ps1 -Flavour community). It reads one file and
/// writes nothing. Exit codes: 0 opens; 2 usage or unreadable; 3 refused by the signature check; 4 signed but does not
/// open at this app's generation. Guard: VerifyFreeBundleCommandTests.
/// </summary>
internal static class VerifyFreeBundleCommand
{
    internal const string Switch = "--verify-free-bundle";

    internal static int Run(string[] args)
    {
        CliAuditHost.AttachToParentConsole();
        var i = Array.FindIndex(args, a => a.Equals(Switch, StringComparison.OrdinalIgnoreCase));
        if (i < 0 || i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
        {
            Console.Error.WriteLine($"free-bundle ERROR: usage: SQLTriage.exe {Switch} <path to free-bundle.dat>");
            return 2;
        }
        return VerifyFile(args[i + 1], null, Console.Out, Console.Error);
    }

    internal static int VerifyFile(string path, IReadOnlyList<BundleSigningKey>? keys, TextWriter o, TextWriter e)
    {
        byte[] file;
        try { file = File.ReadAllBytes(path); }
        catch (Exception ex)
        {
            e.WriteLine($"free-bundle ERROR: cannot read {path}: {ex.GetType().Name}: {ex.Message}");
            return 2;
        }
        return Verify(file, keys, o, e);
    }

    /// <summary>keys = null is the production set; tests pass the fixture set.</summary>
    internal static int Verify(byte[] file, IReadOnlyList<BundleSigningKey>? keys, TextWriter o, TextWriter e)
    {
        if (!BundleEnvelope.TryOpenVerified(file, BundleKind.Free, keys, out var env, out var why))
        {
            e.WriteLine($"free-bundle REFUSED: refused-{why}: {BundleRefusalWording.Because(why)}.");
            return 3;
        }

        int gen = -1;
        try
        {
            VerifiedBundle.Open(env!, inner => FreeBundleCodec.Unpack(inner, out gen));
        }
        catch (Exception ex)
        {
            e.WriteLine($"free-bundle REFUSED: signed by key {env!.KeyIdHex}. It does not open at this app's "
                + $"generation {FreeBundleCodec.Generation} (bundle generation {gen}): {ex.GetType().Name}.");
            return 4;
        }

        o.WriteLine($"free-bundle OK: key {env!.KeyIdHex}, generation {gen}.");
        return 0;
    }
}
