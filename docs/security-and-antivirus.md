---
layout: default
title: SQLTriage — Antivirus, SmartScreen & How to Verify the Download
description: Why a new SQLTriage build may still trip Windows SmartScreen or a generic antivirus heuristic, and how to check the download is safe — open source, code-signed, VirusTotal, no telemetry.
---
<!-- In the name of God, the Merciful, the Compassionate -->
<!-- Bismillah ar-Rahman ar-Raheem -->

# Windows may warn you the first time — here's why, and how to verify

You get SQLTriage Community from the form at [sqldba.org/get-sqltriage](https://www.sqldba.org/get-sqltriage/).
`SQLTriage.exe` and the PowerShell scripts in that download are **code-signed**. Even so, Windows
SmartScreen may show *"Windows protected your PC"* on first run while the signing certificate builds
reputation, and an occasional antivirus may flag the file with a **generic, machine-learning** detection
(names like `Trojan.MSILZilla` or `Heur.*`). **This is a false positive** — and rather than ask you to
take our word for it, here is why it happens and how you can check the file yourself.

## Why it happens (the honest version)

- SQLTriage ships as a **single self-contained `.exe`** with the .NET runtime bundled and
  ahead-of-time compiled. To a generic heuristic, "a self-extracting executable that unpacks and loads
  compiled code" looks structurally similar to a packer — the same shape a great many legitimate .NET
  apps share. SmartScreen trusts a file once its signer and the file have built download reputation;
  a new build, or a certificate that is still new, has little reputation yet, so it gets the cautious
  treatment.
- It is **not** a signature match against known malware — it is a probabilistic guess by a model, and it
  does not reproduce reliably from build to build.

## How to verify it yourself

1. **The source is open.** Everything the community edition does is on
   [GitHub](https://github.com/SQLAdrian/SQLTriage) — read it, or build it yourself. There is no
   obfuscation.
2. **Check the signature.** Right-click `SQLTriage.exe` → *Properties* → *Digital Signatures*, or run:

   ```powershell
   Get-AuthenticodeSignature .\SQLTriage.exe | Format-List Status, SignerCertificate
   ```

   `Status` should be `Valid`. If it says anything else, or the file has no signature, do not run it:
   email info@sqldba.org.
3. **Scan it independently.** Upload the exe to [VirusTotal](https://www.virustotal.com) — it is clean
   across the overwhelming majority of engines, with at most a stray generic heuristic.
4. **It does not phone home silently.** SQLTriage is **agentless and read-only by default**, and there
   is no hidden telemetry. It does make a small number of network calls beyond the SQL connections you
   configure, and every one is either off by default or requires you to configure it: a GitHub
   release-version check on startup (`Updates:Enabled=false` turns it off), the update download only
   when you click Apply, the WebView2 runtime installer only if you click Install, and notification
   calls (email/webhook/PagerDuty/WhatsApp/portal) only for a channel you explicitly configure. The
   full, code-derived list is `SECURITY.md`'s egress inventory. Watch it with a firewall if you like.

## To allow it

- **SmartScreen:** *More info → Run anyway*.
- **Antivirus:** if it is quarantined, restore it and add an exception, or submit it to your vendor as a
  false positive — vendors typically clear a generic FP within minutes of a report.

## What's next

Builds are now signed, and SmartScreen warnings fade as the certificate builds reputation. Until then
we would rather tell you exactly what you are seeing and how to check it than hide behind a "just
disable your antivirus" hand-wave. An audit tool should hold itself to the same standard it holds
your servers to.
