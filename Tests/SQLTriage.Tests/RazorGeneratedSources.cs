/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;

namespace SQLTriage.Tests;

/// <summary>
/// Reads the C# the Razor source generator wrote for every <c>.razor</c> file, out of the COMPILED product assembly's
/// embedded portable PDB (lane antigravity-waves-1-7-land, brief section 3, C2-05).
///
/// <para><b>WHY.</b> A census that must see the code of a Razor page has two honest sources: a syntax tree of the C#
/// the compiler really compiled, or nothing. Reading <c>.razor</c> text and cutting the <c>@code</c> block out by
/// characters is a tripwire, not a guarantee (2026-09-11 ruling). The generated <c>*_razor.g.cs</c> documents are
/// embedded in the assembly (SQLTriage.csproj, the EmbedAllSources comment: they are the 155-document residual
/// <see cref="EmbeddedSourceCensusTests"/> pins), so their TEXT can be read here and parsed with Roslyn
/// (<see cref="Parse"/>, with the symbols the build used).
/// The generated text carries <c>#line</c> directives, so a caller that asks the tree for a MAPPED line span reports
/// the line in the <c>.razor</c> file.</para>
///
/// <para><b>IT THROWS; IT NEVER RETURNS NOTHING.</b> No embedded PDB (a Debug build), no Razor document, or a document
/// whose text cannot be inflated is an exception. A census that could not read its input must fail, never pass over
/// an empty set, and never fall back to scanning <c>.razor</c> characters.</para>
///
/// <para><b>WHO MAY CALL IT.</b> A test class that calls <see cref="Read"/> reads the product's PE file, so
/// <see cref="ProductCountGuardCensusTests"/> puts it in its population: call
/// <see cref="ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn"/> first (the
/// embedded PDB exists in Release only). The set of documents follows the BUILD PROFILE: a page a profile removes has
/// no document in that profile's assembly. Liveness: <see cref="RazorGeneratedSourcesTests"/>.</para>
/// </summary>
internal static class RazorGeneratedSources
{
    /// <summary>One Razor-generated document: the path the compiler recorded and the C# text it compiled.</summary>
    internal sealed record Document(string DocumentPath, string Text)
    {
        /// <summary>Forward-slash form of the recorded path.</summary>
        public string NormalizedPath => DocumentPath.Replace('\\', '/');

        /// <summary>The path below the generator's output folder, e.g. <c>Pages/DiskIo_razor.g.cs</c>.</summary>
        public string GeneratedRelativePath
        {
            get
            {
                var p = NormalizedPath;
                var i = p.LastIndexOf(EmbeddedSourceAnalyzer.RazorGeneratorPathSegment + "/", StringComparison.Ordinal);
                return i < 0 ? p : p.Substring(i + EmbeddedSourceAnalyzer.RazorGeneratorPathSegment.Length + 1);
            }
        }

        /// <summary>The repo-relative <c>.razor</c> path this document was generated from, e.g.
        /// <c>Pages/DiskIo.razor</c> (the inverse of
        /// <see cref="EmbeddedSourceAnalyzer.GeneratedDocumentPathForRazorPage"/>).</summary>
        public string RazorPath
        {
            get
            {
                var rel = GeneratedRelativePath;
                foreach (var suffix in new[] { EmbeddedSourceAnalyzer.RazorGeneratedSuffix, EmbeddedSourceAnalyzer.RazorGeneratedDeclSuffix })
                    if (rel.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                        return rel.Substring(0, rel.Length - suffix.Length) + ".razor";
                return rel;
            }
        }
    }

    /// <summary>
    /// The <c>CompilationOptions</c> custom-debug-information kind: the record the compiler writes into a portable
    /// PDB of the options it was run with, as null-terminated UTF-8 key and value pairs. The key <c>define</c> holds
    /// the preprocessor symbols, comma separated. PROVED present in this product's PDB on 2026-12-01 (18 symbols on a
    /// full build, SQLT_NO_PREVIEW among them).
    /// </summary>
    internal static readonly Guid CompilationOptionsKind = new Guid("B5FEEC05-8CD0-4A83-96DA-466284BB4BD8");

    /// <summary>
    /// The preprocessor symbols the product assembly was COMPILED with, read from the PDB's own record of the
    /// compilation. A caller must parse a generated document with exactly these (<see cref="Parse"/> does): a page
    /// that holds <c>#if</c> between markup (Components/Layout/NavMenu.razor does) generates text that is only valid
    /// C# in the regions the real build compiled, so parsing it with no symbol reads text the compiler never saw
    /// (MEASURED 2026-12-01: NavMenu gave CS1002 and CS1525 that way). Throws when the record or its <c>define</c>
    /// key is missing: a guessed symbol set would be a census over the wrong code.
    /// </summary>
    internal static IReadOnlyList<string> PreprocessorSymbols(string assemblyPath) =>
        WithPdb(assemblyPath, md =>
        {
            foreach (var handle in md.CustomDebugInformation)
            {
                var cdi = md.GetCustomDebugInformation(handle);
                if (md.GetGuid(cdi.Kind) != CompilationOptionsKind) continue;

                var parts = Encoding.UTF8.GetString(md.GetBlobBytes(cdi.Value)).Split('\0');
                for (var i = 0; i + 1 < parts.Length; i += 2)
                    if (parts[i] == "define")
                        return (IReadOnlyList<string>)parts[i + 1]
                            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            }

            throw new InvalidOperationException(
                "RAZOR GENERATED SOURCES CANNOT BE READ: " + assemblyPath + " records no preprocessor symbols (no 'define' "
                + "key in a CompilationOptions row of its PDB), so the generated text cannot be parsed the way it was compiled.");
        });

    /// <summary>The syntax tree of one generated document, parsed with the symbols the build used
    /// (<see cref="PreprocessorSymbols"/>).</summary>
    internal static Microsoft.CodeAnalysis.SyntaxTree Parse(Document document, IReadOnlyList<string> preprocessorSymbols) =>
        Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(
            document.Text,
            new Microsoft.CodeAnalysis.CSharp.CSharpParseOptions(preprocessorSymbols: preprocessorSymbols),
            path: document.NormalizedPath);

    private static T WithPdb<T>(string assemblyPath, Func<MetadataReader, T> read)
    {
        if (string.IsNullOrWhiteSpace(assemblyPath))
            throw new InvalidOperationException(
                "RAZOR GENERATED SOURCES CANNOT BE READ: the product assembly's location is an empty string.");
        if (!File.Exists(assemblyPath))
            throw new FileNotFoundException(
                "RAZOR GENERATED SOURCES CANNOT BE READ: the product assembly is not on disk: " + assemblyPath, assemblyPath);

        using var stream = File.OpenRead(assemblyPath);
        using var pe = new PEReader(stream);

        var embedded = pe.ReadDebugDirectory()
            .Where(e => e.Type == DebugDirectoryEntryType.EmbeddedPortablePdb).ToList();
        if (embedded.Count == 0)
            throw new InvalidOperationException(
                "RAZOR GENERATED SOURCES CANNOT BE READ: " + assemblyPath + " has no embedded portable PDB. That is a "
                + "Debug build (Release embeds it). Re-run in Release; a census with no Razor source to read must fail, "
                + "and must never fall back to scanning .razor text.");

        using var provider = pe.ReadEmbeddedPortablePdbDebugDirectoryData(embedded[0]);
        return read(provider.GetMetadataReader());
    }

    /// <summary>
    /// Every embedded document the Razor source generator produced (<see cref="EmbeddedSourceAnalyzer.EmbeddedDocument.IsRazorGenerated"/>),
    /// with its text, ordered by path. Throws when the assembly, its embedded PDB, any Razor document or its text is
    /// missing or unreadable.
    /// </summary>
    internal static IReadOnlyList<Document> Read(string assemblyPath) => WithPdb(assemblyPath, md => ReadDocuments(md, assemblyPath));

    private static IReadOnlyList<Document> ReadDocuments(MetadataReader md, string assemblyPath)
    {
        var docs = new List<Document>();
        foreach (var handle in md.CustomDebugInformation)
        {
            var cdi = md.GetCustomDebugInformation(handle);
            if (md.GetGuid(cdi.Kind) != EmbeddedSourceAnalyzer.EmbeddedSourceKind) continue;
            if (cdi.Parent.IsNil || cdi.Parent.Kind != HandleKind.Document) continue;

            var name = md.GetString(md.GetDocument((DocumentHandle)cdi.Parent).Name);
            var blob = md.GetBlobBytes(cdi.Value);
            if (!new EmbeddedSourceAnalyzer.EmbeddedDocument(name, blob.Length).IsRazorGenerated) continue;

            var text = SourceText(blob, name);
            if (string.IsNullOrWhiteSpace(text))
                throw new InvalidOperationException(
                    "RAZOR GENERATED SOURCES CANNOT BE READ: the embedded text of " + name + " is empty.");
            docs.Add(new Document(name, text));
        }

        if (docs.Count == 0)
            throw new InvalidOperationException(
                "RAZOR GENERATED SOURCES CANNOT BE READ: " + assemblyPath + " embeds no document under "
                + EmbeddedSourceAnalyzer.RazorGeneratorPathSegment + ". Either the Razor SDK renamed its output folder "
                + "or the build stopped embedding generated sources; a census over Razor code has nothing to read.");

        return docs.OrderBy(d => d.NormalizedPath, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// The text an <c>EmbeddedSource</c> blob carries. The first four bytes are an int32: 0 means the bytes that
    /// follow are the text as stored, any other value is the UNCOMPRESSED size of the raw deflate stream that follows.
    /// A size that does not match what was inflated is an exception, not a shorter text.
    /// </summary>
    private static string SourceText(byte[] blob, string name)
    {
        if (blob.Length < sizeof(int))
            throw new InvalidOperationException("RAZOR GENERATED SOURCES CANNOT BE READ: the blob of " + name + " is truncated.");

        var declared = BitConverter.ToInt32(blob, 0);
        byte[] raw;
        if (declared == 0)
        {
            raw = new byte[blob.Length - sizeof(int)];
            Array.Copy(blob, sizeof(int), raw, 0, raw.Length);
        }
        else
        {
            using var compressed = new MemoryStream(blob, sizeof(int), blob.Length - sizeof(int), writable: false);
            using var deflate = new DeflateStream(compressed, CompressionMode.Decompress);
            using var inflated = new MemoryStream();
            deflate.CopyTo(inflated);
            raw = inflated.ToArray();
            if (raw.Length != declared)
                throw new InvalidOperationException(
                    "RAZOR GENERATED SOURCES CANNOT BE READ: " + name + " declares " + declared + " bytes and inflated to "
                    + raw.Length + ".");
        }

        // The reader strips a byte-order mark; the generated documents carry a UTF-8 one.
        using var reader = new StreamReader(new MemoryStream(raw, writable: false), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }
}
