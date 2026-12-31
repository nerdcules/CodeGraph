using System.Text;
using CodeGraph.Core;
using Scip;

namespace CodeGraph.Indexer;

/// <summary>
/// Turns a SCIP index (https://github.com/sourcegraph/scip) into a graph batch, so any language with a SCIP
/// indexer (scip-java for Java, Kotlin and Scala, scip-python, scip-go, scip-typescript, rust-analyzer, …) gets
/// the graph tools. Definitions become nodes; a reference becomes an edge from the innermost definition whose
/// enclosing range holds it (Calls to methods and members, References to types); <c>is_implementation</c>
/// relationships become Inherits, Implements and Overrides. Ids are <c>scip:</c> plus the SCIP symbol without its version (<see cref="IdOf"/>).
/// Coarser than a native extractor: calls and reads are told apart by the target's kind alone.
/// </summary>
internal static class ScipImport
{
    private const int DefinitionRole = (int)SymbolRole.Definition;
    private const int ImportRole = (int)SymbolRole.Import;
    private const int TestRole = (int)SymbolRole.Test;

    /// <summary>Java and Kotlin test and entry-point annotations, read from the source line above a definition.</summary>
    private static readonly System.Text.RegularExpressions.Regex TestAnnotation =
        new(@"^\s*(@(Test|ParameterizedTest|RepeatedTest|TestFactory|TestTemplate|org\.junit\.[\w.]*Test)\b|#\[(test|tokio::test|async_std::test|rstest|test_case)\b)", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex EntryAnnotation =
        new(@"^\s*@(RequestMapping|GetMapping|PostMapping|PutMapping|DeleteMapping|PatchMapping|Bean|Scheduled|EventListener|KafkaListener|RabbitListener|JmsListener|PostConstruct|PreDestroy)\b", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex OverrideAnnotation =
        new(@"^\s*@(Override|java\.lang\.Override)\b", System.Text.RegularExpressions.RegexOptions.Compiled);

    public static GraphBatch Read(string path, Action<string> log)
    {
        Scip.Index index;
        using (var stream = File.OpenRead(path))
        {
            index = Scip.Index.Parser.ParseFrom(stream);
        }

        var tool = index.Metadata?.ToolInfo is { } toolInfo ? $"{toolInfo.Name} {toolInfo.Version}".Trim() : "scip";
        var root = index.Metadata?.ProjectRoot is { Length: > 0 } uri && Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && parsed.IsFile
            ? Path.GetFullPath(parsed.LocalPath)
            : Path.GetDirectoryName(Path.GetFullPath(path))!;
        var batch = new GraphBatch { Tool = tool, Root = root, Target = Path.GetFullPath(path) };
        var projectName = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var projectId = $"scip:project:{projectName}";
        var frameworkId = $"scip:framework:{projectName}";

        if (tool.StartsWith("rust-analyzer", StringComparison.Ordinal))
        {
            RestoreRustModuleOrder(index, log);
        }

        // Symbol information across documents: kinds decide node shapes and relationship meanings.
        var info = new Dictionary<string, SymbolInformation>(StringComparer.Ordinal);
        foreach (var symbol in index.Documents.SelectMany(d => d.Symbols).Concat(index.ExternalSymbols))
        {
            info.TryAdd(symbol.Symbol, symbol);
        }

        var languages = new Dictionary<string, int>(StringComparer.Ordinal);
        var defined = new Dictionary<string, GraphNode>(StringComparer.Ordinal);
        // What the indexer said, under the keys every route records: the tool is the compiler, its diagnostics are
        // the compile errors, and a symbol kind this importer has no case for (a newer scip.proto, a new language
        // construct) is counted rather than dropped in silence.
        var compileErrors = 0;
        string? firstCompileError = null;
        var unmapped = new Dictionary<string, int>(StringComparer.Ordinal);
        var guessedScopes = 0;
        var definitions = new List<(Document Document, string File, List<(Span Span, string Id, bool IsTest)> Scopes, string[] Lines)>();
        var overrideAnnotated = new List<(string Id, string File)>();
        // Rust: the trait each `impl Trait for Type` header names, by file and line, to resolve impl members exactly.
        var implHeaders = new Dictionary<string, List<(int Line, string Trait)>>(StringComparer.Ordinal);

        // Pass 1: every definition, so references in any document can tell source from external.
        foreach (var document in index.Documents)
        {
            // Generated sources outside the project (Go's test main in the build cache) are not the project's code.
            if (Path.IsPathRooted(document.RelativePath) || document.RelativePath.Replace('\\', '/').StartsWith("../", StringComparison.Ordinal))
            {
                continue;
            }

            var file = Path.GetFullPath(Path.Combine(root, document.RelativePath));
            var language = LanguageOf(document, tool);
            languages[language] = languages.GetValueOrDefault(language) + 1;
            batch.Files.Add(file);
            var fileId = $"scip:file:{document.RelativePath}";
            batch.Nodes.Add(new GraphNode(fileId, NodeKind.File, Path.GetFileName(file), document.RelativePath, null, file, 1, 1, false, Language: language));
            Edge(batch, projectId, fileId, EdgeKind.Contains, file);

            var lines = ReadLines(file, document.Text);
            var scopes = new List<(Span, string, bool)>();
            foreach (var occurrence in document.Occurrences)
            {
                foreach (var diagnostic in occurrence.Diagnostics.Where(d => d.Severity == Severity.Error))
                {
                    compileErrors++;
                    firstCompileError ??= $"{document.RelativePath}({OneBased(RangeOf(occurrence).StartLine)}): {diagnostic.Code} {diagnostic.Message}".Trim();
                }

                var at = (occurrence.SymbolRoles & DefinitionRole) == 0 && occurrence.Symbol.EndsWith('#') ? RangeOf(occurrence).StartLine : -1;
                if (at >= 0 && at < lines.Length && System.Text.RegularExpressions.Regex.IsMatch(lines[at], @"^\s*(unsafe\s+)?impl\b.*\bfor\b"))
                {
                    (implHeaders.TryGetValue(file, out var list) ? list : implHeaders[file] = []).Add((at, occurrence.Symbol));
                }
            }

            foreach (var occurrence in document.Occurrences)
            {
                if ((occurrence.SymbolRoles & DefinitionRole) == 0 || ScipSymbol.Parse(occurrence.Symbol) is not { } symbol)
                {
                    continue;
                }

                var symbolInfo = info.GetValueOrDefault(occurrence.Symbol);
                if (Shape(symbol, symbolInfo, unmapped) is not { } shape)
                {
                    continue;
                }

                var range = RangeOf(occurrence);
                if (shape.Kind == NodeKind.Type && symbolInfo is null or { Kind: SymbolInformation.Types.Kind.UnspecifiedKind })
                {
                    // An index without symbol kinds (rust-analyzer before 2024) says Type for a trait too; the declaration line knows.
                    shape = shape with { TypeKind = TypeKindFromDeclaration(range.StartLine < lines.Length ? lines[range.StartLine] : "", range.StartCharacter) ?? shape.TypeKind };
                }
                var span = EnclosingOf(occurrence) ?? GuessEnclosing(lines, range, language, ref guessedScopes) ?? range;
                var id = IdOf(occurrence.Symbol);
                var annotations = Annotations(lines, range.StartLine);
                var isTest = shape.Kind == NodeKind.Method
                    && ((occurrence.SymbolRoles & TestRole) != 0 || annotations.Any(a => TestAnnotation.IsMatch(a)) || LooksLikeTest(symbol.Name, document.RelativePath, language));
                var signature = symbolInfo?.SignatureDocumentation?.Text is { Length: > 0 } text ? Collapse(text)
                    : FencedCode(symbolInfo?.Documentation) is { } code ? Collapse(code) // scip-python: ```python\ndef f(a) -> None:\n```
                    : symbolInfo?.DisplayName is { Length: > 0 } display ? display
                    : null;
                var declaration = range.StartLine < lines.Length ? lines[range.StartLine] : "";
                var overrides = Modifier(declaration, range.StartCharacter, "override") || annotations.Any(a => OverrideAnnotation.IsMatch(a));
                var fullName = symbol.FullNameFor(language);
                var node = new GraphNode(id, shape.Kind, shape.Name, fullName, signature, file, OneBased(span.StartLine), OneBased(span.EndLine), isTest,
                    shape.TypeKind, AccessibilityOf(declaration, range.StartCharacter, shape.Name, language, symbol.Parent is not null),
                    IsStatic: Modifier(declaration, range.StartCharacter, "static"), IsAbstract: Modifier(declaration, range.StartCharacter, "abstract"),
                    IsAsync: Modifier(declaration, range.StartCharacter, "async"), IsOverride: overrides,
                    MemberKind: shape.MemberKind, Language: language);
                if (!defined.TryAdd(occurrence.Symbol, node))
                {
                    continue; // a second definition (a partial, a forward declaration) adds nothing
                }

                batch.Nodes.Add(node);
                scopes.Add((span, id, isTest));
                var parent = symbol.Parent is { } parentSymbol && defined.TryGetValue(parentSymbol, out var parentNode) ? parentNode.Id : fileId;
                Edge(batch, parent, id, EdgeKind.Contains, file);
                if (shape.Kind == NodeKind.Method && (annotations.Any(a => EntryAnnotation.IsMatch(a)) || symbol.Name == "main"))
                {
                    Edge(batch, frameworkId, id, EdgeKind.InvokedByFramework, file);
                }
                else if (shape.Kind == NodeKind.Method && overrides)
                {
                    overrideAnnotated.Add((id, file));
                }

                if (SearchText.Document(id, [(shape.Name, 3), (fullName, 1), (signature, 2), (string.Join(" ", symbolInfo?.Documentation ?? []), 2)]) is { } search)
                {
                    batch.Search.Add(search);
                }

                batch.EmbeddingTexts[id] = $"{shape.Kind} {fullName}\n{signature}\n{string.Join("\n", symbolInfo?.Documentation ?? [])}";
            }

            // Innermost first: of two scopes holding a reference, the later-starting and earlier-ending one.
            scopes.Sort((a, b) => b.Item1.StartLine != a.Item1.StartLine ? b.Item1.StartLine.CompareTo(a.Item1.StartLine) : a.Item1.EndLine.CompareTo(b.Item1.EndLine));
            definitions.Add((document, file, scopes, lines));
        }

        batch.Language = languages.Count == 0 ? "unknown" : languages.MaxBy(l => l.Value).Key;
        var projectFile = batch.Target!;
        batch.Nodes.Add(new GraphNode(projectId, NodeKind.Project, projectName, projectName, tool, projectFile, 0, 0, false, Language: batch.Language));
        batch.Nodes.Add(new GraphNode(frameworkId, NodeKind.Project, "framework", $"{projectName}.framework", null, projectFile, 0, 0, false, Language: batch.Language));
        Edge(batch, projectId, frameworkId, EdgeKind.Contains, projectFile);

        // Pass 2: references, from the innermost enclosing definition (or the file) to the symbol.
        var externals = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (document, file, scopes, lines) in definitions)
        {
            var fileId = $"scip:file:{document.RelativePath}";
            foreach (var occurrence in document.Occurrences)
            {
                if ((occurrence.SymbolRoles & (DefinitionRole | ImportRole)) != 0 || occurrence.Symbol.StartsWith("local ", StringComparison.Ordinal))
                {
                    continue;
                }

                var at = RangeOf(occurrence);
                var (owner, ownerIsTest) = scopes.FirstOrDefault(s => s.Span.Contains(at)) is { Id: not null } scope ? (scope.Id, scope.IsTest) : (fileId, false);
                if (defined.TryGetValue(occurrence.Symbol, out var target))
                {
                    var kind = target.Kind == NodeKind.Type ? EdgeKind.References : EdgeKind.Calls;
                    if (target.Id == owner || target.Kind == NodeKind.File)
                    {
                        continue;
                    }

                    Edge(batch, owner, target.Id, kind, file);
                    if (ownerIsTest && kind == EdgeKind.Calls)
                    {
                        Edge(batch, target.Id, owner, EdgeKind.TestedBy, file);
                    }

                    // Python constructs by calling the class (`Cache(1)`): scip-python references the class, so the
                    // call to its __init__ is the class reference followed by an argument list.
                    if (target.Kind == NodeKind.Type && target.Language == "python" && FollowedByCall(lines, at)
                        && defined.TryGetValue(occurrence.Symbol + "__init__().", out var init) && init.Id != owner)
                    {
                        Edge(batch, owner, init.Id, EdgeKind.Calls, file);
                        if (ownerIsTest)
                        {
                            Edge(batch, init.Id, owner, EdgeKind.TestedBy, file);
                        }
                    }
                }
                else if (ScipSymbol.Parse(occurrence.Symbol) is { IsMethod: true } external)
                {
                    var id = IdOf(occurrence.Symbol);
                    if (externals.Add(id))
                    {
                        var externalName = DottedNamespaces(batch.Language) || external.Package is "." ? external.FullNameFor(batch.Language) : $"{external.Package}.{external.FullName}";
                        batch.Nodes.Add(new GraphNode(id, NodeKind.External, external.Name, externalName,
                            null, null, 0, 0, false, Language: batch.Language));
                    }

                    Edge(batch, owner, id, EdgeKind.CallsExternal, file);
                }
            }
        }

        // Relationships: what a type extends or implements, what a member overrides or implements. Indexers differ:
        // scip-java lists a type's supertypes transitively and a method's relationship in both directions (the base
        // names its implementation too). Keep the subtype-to-supertype direction and only direct supertypes, as C# does.
        var related = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (symbol, symbolInfo) in info)
        {
            if (defined.ContainsKey(symbol))
            {
                foreach (var relationship in symbolInfo.Relationships.Where(r => r.IsImplementation && r.Symbol != symbol && defined.ContainsKey(r.Symbol)))
                {
                    (related.TryGetValue(symbol, out var set) ? set : related[symbol] = new(StringComparer.Ordinal)).Add(relationship.Symbol);
                }
            }
        }

        // Rust trait impls carry no relationships: the impl descriptor names the trait, and the impl header references
        // it, so impl#[Ledger][IShape]handle_shape() implements IShape#handle_shape() and Ledger implements IShape.
        foreach (var symbol in defined.Keys.ToList())
        {
            if (ScipSymbol.Parse(symbol) is not { ImplTrait: { } trait, Parent: { } self } implMember || !defined.ContainsKey(self))
            {
                continue;
            }

            // The header above the member names the trait exactly; by name, nearest module first, is the fallback.
            var member = defined[symbol];
            var header = implHeaders.GetValueOrDefault(member.FilePath ?? "")?
                .Where(h => h.Line <= member.StartLine - 1 && defined.ContainsKey(h.Trait) && ScipSymbol.Parse(h.Trait)?.Name == trait)
                .OrderByDescending(h => h.Line).Select(h => h.Trait).FirstOrDefault();
            var traitSymbol = header ?? defined.Where(d => d.Value.Kind == NodeKind.Type && d.Value.Name == trait).Select(d => d.Key)
                .OrderByDescending(t => CommonPrefix(t, self)).FirstOrDefault();
            if (traitSymbol is null)
            {
                continue;
            }

            var traitMember = traitSymbol + implMember.Name + "().";
            foreach (var (from, to) in new[] { (symbol, traitMember), (self, traitSymbol) })
            {
                if (defined.ContainsKey(to))
                {
                    (related.TryGetValue(from, out var set) ? set : related[from] = new(StringComparer.Ordinal)).Add(to);
                }
            }
        }

        // scip-python gives a nested class no symbol information, so no relationships: its bases are the type
        // references inside `class Name(...)` on its definition line.
        foreach (var (document, _, _, lines) in definitions)
        {
            foreach (var occurrence in document.Occurrences)
            {
                if ((occurrence.SymbolRoles & DefinitionRole) == 0 || !defined.TryGetValue(occurrence.Symbol, out var type)
                    || type is not { Kind: NodeKind.Type, Language: "python" } || related.ContainsKey(occurrence.Symbol)
                    || info.TryGetValue(occurrence.Symbol, out var known) && known.Relationships.Count > 0)
                {
                    continue;
                }

                var name = RangeOf(occurrence);
                if (name.StartLine >= lines.Length || !System.Text.RegularExpressions.Regex.IsMatch(lines[name.StartLine], @"^\s*class\s+\w+\s*\("))
                {
                    continue;
                }

                foreach (var reference in document.Occurrences)
                {
                    var at = RangeOf(reference);
                    if ((reference.SymbolRoles & DefinitionRole) == 0 && at.StartLine == name.StartLine && at.StartCharacter > name.EndCharacter
                        && reference.Symbol != occurrence.Symbol && defined.TryGetValue(reference.Symbol, out var super) && super.Kind == NodeKind.Type)
                    {
                        (related.TryGetValue(occurrence.Symbol, out var set) ? set : related[occurrence.Symbol] = new(StringComparer.Ordinal)).Add(reference.Symbol);
                    }
                }
            }
        }

        bool IsSupertype(string? sub, string? super) =>
            sub is not null && super is not null && related.TryGetValue(sub, out var supers) && supers.Contains(super);
        foreach (var (symbol, targets) in related)
        {
            var parent = ScipSymbol.Parse(symbol)?.Parent;
            targets.RemoveWhere(t => IsSupertype(ScipSymbol.Parse(t)?.Parent, parent)); // the base pointing at its override
        }

        var overridesInSource = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (symbol, targets) in related)
        {
            var source = defined[symbol];
            foreach (var targetSymbol in targets.Where(t => !targets.Any(m => m != t && IsSupertype(m, t))))
            {
                var target = defined[targetSymbol];
                var kind = source.Kind == NodeKind.Type
                    ? (target.TypeKind == TypeKind.Interface ? EdgeKind.Implements : EdgeKind.Inherits)
                    : (ParentKind(targetSymbol, defined) == TypeKind.Interface ? EdgeKind.Implements : EdgeKind.Overrides);
                Edge(batch, source.Id, target.Id, kind, source.FilePath!);
                overridesInSource.Add(source.Id);
            }
        }

        // An @Override whose base is outside the source (toString, Runnable.run, a framework interface) is called by
        // code the graph does not hold, so it is a framework entry point rather than dead code.
        foreach (var (id, file) in overrideAnnotated.Where(o => !overridesInSource.Contains(o.Id)))
        {
            Edge(batch, frameworkId, id, EdgeKind.InvokedByFramework, file);
        }

        log($"scip: {index.Documents.Count} document(s) from {tool}, {defined.Count} definitions, {externals.Count} external symbols");
        batch.Meta[LanguageMetaKeys.Compiler] = tool;
        batch.Meta[LanguageMetaKeys.CompileErrors] = compileErrors.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (guessedScopes > 0)
        {
            batch.Meta[LanguageMetaKeys.Notes] = $"the index names no enclosing ranges (an older indexer); {guessedScopes} member bodies were found by brace matching in the source";
        }
        if (firstCompileError is not null)
        {
            batch.Meta[LanguageMetaKeys.FirstCompileError] = firstCompileError;
        }

        if (unmapped.Count > 0)
        {
            batch.Meta[LanguageMetaKeys.Unmapped] = string.Join(", ", unmapped.OrderByDescending(u => u.Value).ThenBy(u => u.Key, StringComparer.Ordinal).Select(u => $"{u.Key} x{u.Value}"));
        }

        return batch;
    }

    /// <summary>
    /// rust-analyzer before 1.72 wrote a file module's path reversed: <c>invoice0/m0/Invoice0#</c> for
    /// <c>src/m0/invoice0.rs</c>. Every symbol defined in such a file, and every reference to it from any file,
    /// is rewritten to the path order the file has, so ids and names match what a current rust-analyzer gives.
    /// </summary>
    internal static void RestoreRustModuleOrder(Scip.Index index, Action<string> log)
    {
        var prefixes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var document in index.Documents)
        {
            var modules = RustModulesOf(document.RelativePath);
            if (modules.Count == 0)
            {
                continue;
            }

            foreach (var occurrence in document.Occurrences.Where(o => (o.SymbolRoles & DefinitionRole) != 0))
            {
                if (ScipSymbol.Parse(occurrence.Symbol) is not { } symbol)
                {
                    continue;
                }

                // The file's own modules come first in the real path; an inline `mod tests` inside the file follows them.
                var namespaces = symbol.Descriptors.TakeWhile(d => d.Suffix == ScipSuffix.Namespace).Select(d => d.Name).ToList();
                var restored = namespaces.AsEnumerable().Reverse().ToList();
                if (namespaces.Count < 2 || namespaces.SequenceEqual(restored) || !restored.Take(modules.Count).SequenceEqual(modules))
                {
                    continue;
                }

                var reversed = string.Join("/", namespaces) + "/";
                var at = occurrence.Symbol.IndexOf(reversed, StringComparison.Ordinal);
                if (at >= 0)
                {
                    prefixes[occurrence.Symbol[..(at + reversed.Length)]] = occurrence.Symbol[..at] + string.Join("/", restored) + "/";
                }
            }
        }

        var ordered = prefixes.OrderByDescending(p => p.Key.Length).ToList();
        var rewrittenImpls = 0;
        string Canonical(string s)
        {
            foreach (var (old, replacement) in ordered)
            {
                if (s.StartsWith(old, StringComparison.Ordinal))
                {
                    s = replacement + s[old.Length..];
                    break;
                }
            }

            // The same rust-analyzer named a trait impl's member Type#Trait#member(); today it is impl#[Type][Trait]member(),
            // which the import resolves (the member belongs to Type and implements Trait's). Same id either way.
            var impl = OldImplMember.Match(s);
            if (impl.Success)
            {
                rewrittenImpls++;
                s = $"{impl.Groups["head"].Value}impl#[{impl.Groups["type"].Value}][{impl.Groups["trait"].Value}]{impl.Groups["rest"].Value}";
            }

            return s;
        }

        foreach (var symbolInfo in index.Documents.SelectMany(d => d.Symbols).Concat(index.ExternalSymbols))
        {
            symbolInfo.Symbol = Canonical(symbolInfo.Symbol);
            foreach (var relationship in symbolInfo.Relationships)
            {
                relationship.Symbol = Canonical(relationship.Symbol);
            }
        }

        foreach (var occurrence in index.Documents.SelectMany(d => d.Occurrences))
        {
            occurrence.Symbol = Canonical(occurrence.Symbol);
        }

        if (prefixes.Count > 0)
        {
            log($"scip: restored the module order of {prefixes.Count} file module(s); this rust-analyzer wrote them reversed (fixed in 1.72)");
        }

        if (rewrittenImpls > 0)
        {
            log($"scip: {rewrittenImpls} trait impl member symbol(s) in this rust-analyzer's older Type#Trait#member() form were read as impl members");
        }
    }

    private static readonly System.Text.RegularExpressions.Regex OldImplMember =
        new(@"^(?<head>[^#]*/)(?<type>[^/#`\s]+)#(?<trait>[^/#`\s]+)#(?<rest>[^/#]+)$", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// An index without enclosing ranges (rust-analyzer before late 2023, older scip-java) cannot say which member a
    /// reference sits in, so every call would be lost. The body is found in the source instead: the braces after
    /// the name for brace languages (a declaration that ends in <c>;</c> first has no body), the indented block
    /// for Python. Lines are 0-based, as SCIP ranges are.
    /// </summary>
    internal static Span? GuessEnclosing(string[] lines, Span name, string language, ref int guessed)
    {
        if (name.EndLine >= lines.Length)
        {
            return null;
        }

        if (language == "python")
        {
            var indent = Indent(lines[name.StartLine]);
            var last = name.StartLine;
            for (var i = name.StartLine + 1; i < lines.Length; i++)
            {
                if (lines[i].Trim().Length == 0)
                {
                    continue;
                }

                if (Indent(lines[i]) <= indent)
                {
                    break;
                }

                last = i;
            }

            if (last == name.StartLine)
            {
                return null;
            }

            guessed++;
            return new Span(name.StartLine, 0, last, lines[last].Length);
        }

        var depth = 0;
        var opened = false;
        for (int line = name.EndLine, column = name.EndCharacter; line < lines.Length; line++, column = 0)
        {
            var text = lines[line];
            var inString = '\0';
            for (var i = column; i < text.Length; i++)
            {
                var c = text[i];
                if (inString != '\0')
                {
                    if (c == '\\')
                    {
                        i++;
                    }
                    else if (c == inString)
                    {
                        inString = '\0';
                    }

                    continue;
                }

                if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
                {
                    break;
                }

                // A char literal like '{' would miscount; a quote followed by a letter and a quote is one.
                if (c == '"' || (c == '\'' && i + 2 < text.Length && text[i + 2] == '\'' && text[i + 1] != '\\'))
                {
                    inString = c;
                    continue;
                }

                if (!opened && c == ';')
                {
                    return null;
                }

                if (c == '{')
                {
                    depth++;
                    opened = true;
                }
                else if (c == '}' && opened && --depth == 0)
                {
                    guessed++;
                    return new Span(name.StartLine, 0, line, i + 1);
                }
            }
        }

        return null;

        static int Indent(string line) => line.Length - line.TrimStart().Length;
    }

    /// <summary><c>src/m0/invoice0.rs</c> is module <c>m0::invoice0</c>; <c>mod.rs</c>, <c>main.rs</c> and <c>lib.rs</c> name the folder's module.</summary>
    internal static List<string> RustModulesOf(string relativePath)
    {
        var path = relativePath.Replace('\\', '/');
        var src = path.LastIndexOf("src/", StringComparison.Ordinal);
        var rest = src >= 0 ? path[(src + 4)..] : path;
        if (rest.EndsWith(".rs", StringComparison.Ordinal))
        {
            rest = rest[..^3];
        }

        var parts = rest.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (parts.Count > 0 && parts[^1] is "mod" or "main" or "lib")
        {
            parts.RemoveAt(parts.Count - 1);
        }

        return parts;
    }

    /// <summary>
    /// Lines for the log once an index is read: the tool, the language versions the build file names, errors the
    /// indexer reported, and the kinds this importer has no case for. Loud when the graph is missing code.
    /// </summary>
    public static IEnumerable<string> CompilerSummary(GraphBatch batch)
    {
        var versions = batch.Meta.GetValueOrDefault(LanguageMetaKeys.LanguageVersions) is { Length: > 0 } v ? $"code uses {v}" : "language version not named by the build file";
        yield return $"compiler: {batch.Meta.GetValueOrDefault(LanguageMetaKeys.Compiler, batch.Tool ?? "scip")}; {versions}; {batch.Meta.GetValueOrDefault(LanguageMetaKeys.CompileErrors, "0")} error(s) reported by the indexer";
        if (batch.Meta.GetValueOrDefault(LanguageMetaKeys.FirstCompileError) is { Length: > 0 } first)
        {
            yield return $"\u26a0 the indexer reported errors; declarations under them may be missing. First: {first}";
        }

        foreach (var note in (batch.Meta.GetValueOrDefault(LanguageMetaKeys.Notes) ?? "").Split("; ", StringSplitOptions.RemoveEmptyEntries))
        {
            yield return $"note: {note}";
        }

        if (batch.Meta.GetValueOrDefault(LanguageMetaKeys.Unmapped) is { Length: > 0 } unmapped)
        {
            yield return $"\u26a0 symbol kinds this importer has no case for: {unmapped} (a newer indexer or language construct; the node is not recorded)";
        }
    }

    /// <summary>
    /// <c>scip:</c> plus the symbol without its version field, so a release bump (<c>1.0</c> to <c>1.1</c>, JDK 21 to
    /// 27) keeps every id: <c>scip:semanticdb maven maven/org.acme/shop org/acme/Shop#price().</c>
    /// </summary>
    internal static string IdOf(string symbol)
    {
        // scheme, manager, package, version: skip three separators (a doubled space is a literal space), then drop the fourth field.
        var i = 0;
        int[] separators = new int[4];
        for (var f = 0; f < 4; f++)
        {
            while (i < symbol.Length && !(symbol[i] == ' ' && (i + 1 >= symbol.Length || symbol[i + 1] != ' ')))
            {
                i += symbol[i] == ' ' ? 2 : 1;
            }

            if (i >= symbol.Length)
            {
                return ScipPrefix + symbol;
            }

            separators[f] = i++;
        }

        return ScipPrefix + symbol[..separators[2]] + symbol[separators[3]..];
    }

    internal const string ScipPrefix = "scip:";

    /// <summary>JVM languages name packages with dots: <c>org.acme.shop.Cart.add</c>, not <c>org/acme/shop/Cart.add</c>.</summary>
    internal static bool DottedNamespaces(string language) => language is Languages.Java or "kotlin" or "scala";

    private static int CommonPrefix(string a, string b)
    {
        var n = 0;
        while (n < a.Length && n < b.Length && a[n] == b[n])
        {
            n++;
        }

        return n;
    }

    private static bool FollowedByCall(string[] lines, Span at)
    {
        if (at.EndLine >= lines.Length)
        {
            return false;
        }

        var line = lines[at.EndLine];
        var i = at.EndCharacter;
        while (i < line.Length && line[i] == ' ')
        {
            i++;
        }

        return i < line.Length && line[i] == '(';
    }

    /// <summary>The code in a documentation entry that is one fenced block, as scip-python writes a declaration.</summary>
    private static string? FencedCode(IEnumerable<string>? documentation)
    {
        var first = documentation?.FirstOrDefault()?.Trim();
        if (first is null || !first.StartsWith("```", StringComparison.Ordinal) || !first.EndsWith("```", StringComparison.Ordinal) || first.Length < 7)
        {
            return null;
        }

        var body = first[3..^3];
        var newline = body.IndexOf('\n');
        return newline < 0 ? null : body[(newline + 1)..].Trim() is { Length: > 0 } code ? code : null;
    }

    private static TypeKind ParentKind(string symbol, Dictionary<string, GraphNode> defined) =>
        ScipSymbol.Parse(symbol)?.Parent is { } parent && defined.TryGetValue(parent, out var node) ? node.TypeKind : TypeKind.None;

    private static void Edge(GraphBatch batch, string from, string to, EdgeKind kind, string file)
    {
        var edge = new GraphEdge(from, to, kind);
        batch.Edges.Add(edge);
        batch.Origins.Add(new EdgeOrigin(edge, file));
    }

    private sealed record NodeShape(NodeKind Kind, TypeKind TypeKind, MemberKind MemberKind, string Name);

    // Kinds that are not nodes by design: parameters, scopes, and constructs no route records.
    private static readonly HashSet<SymbolInformation.Types.Kind> KindsWithoutNodes =
    [
        SymbolInformation.Types.Kind.UnspecifiedKind, SymbolInformation.Types.Kind.Parameter, SymbolInformation.Types.Kind.TypeParameter,
        SymbolInformation.Types.Kind.SelfParameter, SymbolInformation.Types.Kind.ThisParameter, SymbolInformation.Types.Kind.ParameterLabel,
        SymbolInformation.Types.Kind.File, SymbolInformation.Types.Kind.Package, SymbolInformation.Types.Kind.Namespace, SymbolInformation.Types.Kind.Module,
        SymbolInformation.Types.Kind.PackageObject, SymbolInformation.Types.Kind.Library, SymbolInformation.Types.Kind.Macro, SymbolInformation.Types.Kind.Modifier,
    ];

    private static NodeShape? Shape(ScipSymbol symbol, SymbolInformation? info, Dictionary<string, int> unmapped)
    {
        var kind = info?.Kind ?? SymbolInformation.Types.Kind.UnspecifiedKind;
        var name = symbol.Name;
        if (!Enum.IsDefined(kind))
        {
            // A kind from a newer scip.proto than the vendored one: the suffix still says what it is, and the number says what to add.
            unmapped[$"SymbolKind.{(int)kind}"] = unmapped.GetValueOrDefault($"SymbolKind.{(int)kind}") + 1;
        }

        switch (kind)
        {
            case SymbolInformation.Types.Kind.Class or SymbolInformation.Types.Kind.Object or SymbolInformation.Types.Kind.SingletonClass:
                return new(NodeKind.Type, TypeKind.Class, MemberKind.Ordinary, name);
            case SymbolInformation.Types.Kind.Struct or SymbolInformation.Types.Kind.Union:
                return new(NodeKind.Type, TypeKind.Struct, MemberKind.Ordinary, name);
            case SymbolInformation.Types.Kind.Interface or SymbolInformation.Types.Kind.Trait or SymbolInformation.Types.Kind.Protocol or SymbolInformation.Types.Kind.TypeClass:
                return new(NodeKind.Type, TypeKind.Interface, MemberKind.Ordinary, name);
            case SymbolInformation.Types.Kind.Enum:
                return new(NodeKind.Type, TypeKind.Enum, MemberKind.Ordinary, name);
            case SymbolInformation.Types.Kind.TypeAlias:
                return new(NodeKind.Type, TypeKind.TypeAlias, MemberKind.Ordinary, name);
            case SymbolInformation.Types.Kind.Attribute when symbol.Suffix == ScipSuffix.Type:
                return new(NodeKind.Type, TypeKind.Annotation, MemberKind.Ordinary, name);
            // Interface and trait members: Go's MethodSpecification carries a term suffix, not a method one.
            case SymbolInformation.Types.Kind.MethodSpecification or SymbolInformation.Types.Kind.TraitMethod
                or SymbolInformation.Types.Kind.ProtocolMethod or SymbolInformation.Types.Kind.AbstractMethod or SymbolInformation.Types.Kind.PureVirtualMethod:
                return new(NodeKind.Method, TypeKind.None, MemberKind.Ordinary, name);
            case SymbolInformation.Types.Kind.Constructor:
                return new(NodeKind.Method, TypeKind.None, MemberKind.Constructor, "constructor");
            case SymbolInformation.Types.Kind.Property or SymbolInformation.Types.Kind.StaticProperty or SymbolInformation.Types.Kind.Getter or SymbolInformation.Types.Kind.Setter or SymbolInformation.Types.Kind.Accessor:
                return new(NodeKind.Property, TypeKind.None, MemberKind.Ordinary, name);
            case SymbolInformation.Types.Kind.Field or SymbolInformation.Types.Kind.StaticField or SymbolInformation.Types.Kind.Constant or SymbolInformation.Types.Kind.EnumMember
                or SymbolInformation.Types.Kind.Variable or SymbolInformation.Types.Kind.StaticVariable or SymbolInformation.Types.Kind.StaticDataMember:
                return symbol.Suffix == ScipSuffix.Term ? new(NodeKind.Field, TypeKind.None, MemberKind.Ordinary, name) : null;
            case SymbolInformation.Types.Kind.Parameter or SymbolInformation.Types.Kind.TypeParameter or SymbolInformation.Types.Kind.SelfParameter
                or SymbolInformation.Types.Kind.ThisParameter or SymbolInformation.Types.Kind.File or SymbolInformation.Types.Kind.Package
                or SymbolInformation.Types.Kind.Namespace or SymbolInformation.Types.Kind.Module or SymbolInformation.Types.Kind.PackageObject:
                return null;
        }

        // No kind (older indexers), or a kind without a case above (Function, Method, Event, Operator): the descriptor suffix says enough.
        NodeShape? bySuffix = symbol.Suffix switch
        {
            ScipSuffix.Type => new(NodeKind.Type, TypeKind.Class, MemberKind.Ordinary, name),
            ScipSuffix.Method when name is "<init>" or "<constructor>" or "__init__" => new(NodeKind.Method, TypeKind.None, MemberKind.Constructor, "constructor"),
            ScipSuffix.Method => new(NodeKind.Method, TypeKind.None, MemberKind.Ordinary, name),
            ScipSuffix.Term => new(NodeKind.Field, TypeKind.None, MemberKind.Ordinary, name),
            _ => null,
        };
        if (bySuffix is null && Enum.IsDefined(kind) && !KindsWithoutNodes.Contains(kind))
        {
            unmapped[$"SymbolKind.{kind}"] = unmapped.GetValueOrDefault($"SymbolKind.{kind}") + 1;
        }

        return bySuffix;
    }

    /// <summary>
    /// SCIP records no modifiers, so they are read off the declaration's own line, before the name: enough for
    /// dead-code analysis to tell private from public. Java without a modifier is package-private (Internal);
    /// Python marks private with a leading underscore and Go with a lower-case first letter.
    /// </summary>
    private static Accessibility AccessibilityOf(string line, int nameColumn, string name, string language, bool isMember)
    {
        var before = nameColumn > 0 && nameColumn <= line.Length ? line[..nameColumn] : line;
        if (System.Text.RegularExpressions.Regex.IsMatch(before, @"\bprivate\b") || name.StartsWith('#'))
        {
            return Accessibility.Private;
        }

        if (System.Text.RegularExpressions.Regex.IsMatch(before, @"\bprotected\b"))
        {
            return Accessibility.Protected;
        }

        if (System.Text.RegularExpressions.Regex.IsMatch(before, @"\b(public|export)\b"))
        {
            return Accessibility.Public;
        }

        if (System.Text.RegularExpressions.Regex.IsMatch(before, @"\binternal\b"))
        {
            return Accessibility.Internal;
        }

        return language switch
        {
            Languages.Java => Accessibility.Internal,
            "python" => name.StartsWith('_') && !name.StartsWith("__", StringComparison.Ordinal) ? Accessibility.Private : Accessibility.Public,
            "go" => name.Length > 0 && char.IsLower(name[0]) ? Accessibility.Internal : Accessibility.Public,
            // TypeScript and Kotlin members are public by default; an unexported top-level TypeScript declaration is module-private.
            Languages.TypeScript or Languages.JavaScript when !isMember => Accessibility.Internal,
            _ => Accessibility.Public,
        };
    }

    /// <summary>The keyword before a type's name on its declaration line: <c>trait</c>, <c>interface</c>, <c>enum</c>, <c>struct</c>.</summary>
    private static TypeKind? TypeKindFromDeclaration(string line, int nameColumn)
    {
        var before = nameColumn > 0 && nameColumn <= line.Length ? line[..nameColumn] : line;
        if (System.Text.RegularExpressions.Regex.IsMatch(before, @"\b(trait|interface|protocol)\s*$"))
        {
            return TypeKind.Interface;
        }

        if (System.Text.RegularExpressions.Regex.IsMatch(before, @"\benum\s*$"))
        {
            return TypeKind.Enum;
        }

        return System.Text.RegularExpressions.Regex.IsMatch(before, @"\bstruct\s*$") ? TypeKind.Struct : null;
    }

    private static bool Modifier(string line, int nameColumn, string modifier)
    {
        var before = nameColumn > 0 && nameColumn <= line.Length ? line[..nameColumn] : line;
        return System.Text.RegularExpressions.Regex.IsMatch(before, $@"\b{modifier}\b");
    }

    private static bool LooksLikeTest(string name, string path, string language) => language switch
    {
        "python" => name.StartsWith("test_", StringComparison.Ordinal) && Path.GetFileName(path).StartsWith("test", StringComparison.Ordinal),
        "go" => name.StartsWith("Test", StringComparison.Ordinal) && path.EndsWith("_test.go", StringComparison.Ordinal),
        "rust" => false,
        _ => false,
    };

    private static string LanguageOf(Document document, string tool)
    {
        if (document.Language is { Length: > 0 } language)
        {
            return language.ToLowerInvariant() switch
            {
                "typescriptreact" => Languages.TypeScript,
                "javascriptreact" => Languages.JavaScript,
                var other => other,
            };
        }

        return Path.GetExtension(document.RelativePath).ToLowerInvariant() switch
        {
            ".java" => Languages.Java,
            ".kt" or ".kts" => "kotlin",
            ".scala" => "scala",
            ".py" => "python",
            ".go" => "go",
            ".rs" => "rust",
            ".rb" => "ruby",
            ".ts" or ".tsx" or ".mts" or ".cts" => Languages.TypeScript,
            ".js" or ".jsx" or ".mjs" or ".cjs" => Languages.JavaScript,
            ".cs" => "csharp-scip",
            _ => tool.Split(' ')[0].Replace("scip-", "", StringComparison.Ordinal),
        };
    }

    private static string[] ReadLines(string file, string? text)
    {
        if (!string.IsNullOrEmpty(text))
        {
            return text.Split('\n');
        }

        try
        {
            return File.ReadAllLines(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>The annotation lines directly above (and on) a definition's line, for Java and Kotlin.</summary>
    private static List<string> Annotations(string[] lines, int line)
    {
        var found = new List<string>();
        // Java and Python annotations start with @, Rust attributes with #[.
        static bool IsAnnotation(string trimmed) => trimmed.StartsWith('@') || trimmed.StartsWith("#[", StringComparison.Ordinal);
        if (line < lines.Length && IsAnnotation(lines[line].TrimStart()))
        {
            found.Add(lines[line]);
        }

        // The source can be missing or shorter than the index says (moved, edited since): read only what exists.
        for (var i = Math.Min(line, lines.Length) - 1; i >= 0 && i >= line - 8; i--)
        {
            var trimmed = lines[i].TrimStart();
            if (IsAnnotation(trimmed))
            {
                found.Add(lines[i]);
            }
            else if (trimmed.Length > 0 && !trimmed.StartsWith("//", StringComparison.Ordinal) && !trimmed.StartsWith('*') && !trimmed.StartsWith("/*", StringComparison.Ordinal))
            {
                break;
            }
        }

        return found;
    }

    private static string Collapse(string text)
    {
        var one = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim();
        return one.Length > 240 ? one[..239] + "…" : one;
    }

    internal readonly record struct Span(int StartLine, int StartCharacter, int EndLine, int EndCharacter)
    {
        public bool Contains(Span other) =>
            (other.StartLine > StartLine || (other.StartLine == StartLine && other.StartCharacter >= StartCharacter))
            && (other.StartLine < EndLine || (other.StartLine == EndLine && other.StartCharacter <= EndCharacter));
    }

    // Older indexers (scip-typescript among them) still write the packed, deprecated range fields.
#pragma warning disable CS0612
    private static Span RangeOf(Occurrence occurrence) => Possible(occurrence.TypedRangeCase switch
    {
        Occurrence.TypedRangeOneofCase.SingleLineRange => new Span(occurrence.SingleLineRange.Line, occurrence.SingleLineRange.StartCharacter, occurrence.SingleLineRange.Line, occurrence.SingleLineRange.EndCharacter),
        Occurrence.TypedRangeOneofCase.MultiLineRange => new Span(occurrence.MultiLineRange.StartLine, occurrence.MultiLineRange.StartCharacter, occurrence.MultiLineRange.EndLine, occurrence.MultiLineRange.EndCharacter),
        _ => Packed(occurrence.Range),
    }) ?? default;

    private static Span? EnclosingOf(Occurrence occurrence) => Possible(occurrence.TypedEnclosingRangeCase switch
    {
        Occurrence.TypedEnclosingRangeOneofCase.SingleLineEnclosingRange => new Span(occurrence.SingleLineEnclosingRange.Line, occurrence.SingleLineEnclosingRange.StartCharacter, occurrence.SingleLineEnclosingRange.Line, occurrence.SingleLineEnclosingRange.EndCharacter),
        Occurrence.TypedEnclosingRangeOneofCase.MultiLineEnclosingRange => new Span(occurrence.MultiLineEnclosingRange.StartLine, occurrence.MultiLineEnclosingRange.StartCharacter, occurrence.MultiLineEnclosingRange.EndLine, occurrence.MultiLineEnclosingRange.EndCharacter),
        _ => Packed(occurrence.EnclosingRange),
    });
#pragma warning restore CS0612

    /// <summary>
    /// The range, or null if no file can have it: a negative number, or an end line before the start line. A damaged
    /// index then reads as one that leaves the range out. A range past the end of the file is kept: the source can be
    /// missing or edited since.
    /// </summary>
    private static Span? Possible(Span? range) =>
        range is { StartLine: >= 0, StartCharacter: >= 0, EndCharacter: >= 0 } span && span.EndLine >= span.StartLine ? span : null;

    /// <summary>The line as the graph counts it, from 1. The largest number stays as it is, because adding to it wraps.</summary>
    private static int OneBased(int line) => line == int.MaxValue ? line : line + 1;

    /// <summary>The deprecated packed form: [line, start, end] on one line, or [startLine, start, endLine, end].</summary>
    private static Span? Packed(IReadOnlyList<int> range) => range.Count switch
    {
        3 => new Span(range[0], range[1], range[0], range[2]),
        4 => new Span(range[0], range[1], range[2], range[3]),
        _ => null,
    };
}

internal enum ScipSuffix { None, Namespace, Type, Term, Method, TypeParameter, Parameter, Meta, Macro }

/// <summary>A parsed SCIP symbol: <c>scheme manager package version descriptors</c>, or a local.</summary>
internal sealed record ScipSymbol(string Scheme, string Package, IReadOnlyList<(string Name, ScipSuffix Suffix)> Descriptors, string? Parent, string? ImplTrait = null)
{
    public string Name => Descriptors.Count == 0 ? "" : Descriptors[^1].Name;

    public ScipSuffix Suffix => Descriptors.Count == 0 ? ScipSuffix.None : Descriptors[^1].Suffix;

    public bool IsMethod => Suffix == ScipSuffix.Method;

    /// <summary>Namespaces as a path, then types and members dotted: <c>src/app/user.service.ts/UserService.load</c>.</summary>
    public string FullName
    {
        get
        {
            var sb = new StringBuilder();
            foreach (var (name, suffix) in Descriptors)
            {
                if (suffix is ScipSuffix.TypeParameter or ScipSuffix.Parameter)
                {
                    continue;
                }

                if (sb.Length > 0)
                {
                    sb.Append(sb[^1] == '/' ? "" : ".");
                }

                sb.Append(name);
                if (suffix == ScipSuffix.Namespace)
                {
                    sb.Append('/');
                }
            }

            return sb.ToString().TrimEnd('/');
        }
    }

    /// <summary><see cref="FullName"/>, with namespaces dotted for the languages that write them so.</summary>
    public string FullNameFor(string language) => ScipImport.DottedNamespaces(language) ? FullName.Replace('/', '.') : FullName;

    public static ScipSymbol? Parse(string symbol)
    {
        if (string.IsNullOrEmpty(symbol) || symbol.StartsWith("local ", StringComparison.Ordinal))
        {
            return null;
        }

        var i = 0;
        var fields = new string[4];
        for (var f = 0; f < 4; f++)
        {
            var sb = new StringBuilder();
            while (i < symbol.Length)
            {
                if (symbol[i] == ' ')
                {
                    if (i + 1 < symbol.Length && symbol[i + 1] == ' ')
                    {
                        sb.Append(' '); // a doubled space is a literal one
                        i += 2;
                        continue;
                    }

                    break;
                }

                sb.Append(symbol[i++]);
            }

            fields[f] = sb.ToString();
            if (i >= symbol.Length)
            {
                return null;
            }

            i++; // the separating space
        }

        var descriptors = new List<(string, ScipSuffix)>();
        var starts = new List<int>();
        while (i < symbol.Length)
        {
            starts.Add(i);
            if (symbol[i] == '[' || symbol[i] == '(')
            {
                var close = symbol[i] == '[' ? ']' : ')';
                var end = symbol.IndexOf(close, i + 1);
                if (end < 0)
                {
                    return null;
                }

                var bracketed = symbol[(i + 1)..end];
                if (bracketed.Length >= 2 && bracketed[0] == '`' && bracketed[^1] == '`')
                {
                    bracketed = bracketed[1..^1].Replace("``", "`"); // rust-analyzer escapes `Boxed<T>` inside brackets too
                }

                descriptors.Add((bracketed, symbol[i] == '[' ? ScipSuffix.TypeParameter : ScipSuffix.Parameter));
                i = end + 1;
                continue;
            }

            var name = ReadName(symbol, ref i);
            if (name is null || i >= symbol.Length)
            {
                return null;
            }

            switch (symbol[i])
            {
                case '/': descriptors.Add((name, ScipSuffix.Namespace)); i++; break;
                case '#': descriptors.Add((name, ScipSuffix.Type)); i++; break;
                case '.': descriptors.Add((name, ScipSuffix.Term)); i++; break;
                case ':': descriptors.Add((name, ScipSuffix.Meta)); i++; break;
                case '!': descriptors.Add((name, ScipSuffix.Macro)); i++; break;
                case '(':
                    var end = symbol.IndexOf(')', i);
                    if (end < 0 || end + 1 >= symbol.Length || symbol[end + 1] != '.')
                    {
                        return null;
                    }

                    descriptors.Add((name, ScipSuffix.Method));
                    i = end + 2;
                    break;
                default:
                    return null;
            }
        }

        // The parent is the symbol without its last descriptor, unless that leaves only namespaces (a file or package).
        string? parent = null;
        for (var d = descriptors.Count - 2; d >= 0; d--)
        {
            if (descriptors[d].Item2 is ScipSuffix.Type or ScipSuffix.Term or ScipSuffix.Method)
            {
                parent = symbol[..starts[d + 1]];
                break;
            }
        }

        // Rust: rust-analyzer names an impl block's members impl#[SelfType][Trait]member(). The member belongs to
        // the self type (a sibling struct or enum symbol), and a trait impl implements the trait.
        string? implTrait = null;
        var impl = descriptors.FindIndex(d => d is ("impl", ScipSuffix.Type));
        if (impl >= 0 && impl + 1 < descriptors.Count && descriptors[impl + 1].Item2 == ScipSuffix.TypeParameter)
        {
            var self = StripGenerics(descriptors[impl + 1].Item1);
            var traitAt = impl + 2 < descriptors.Count && descriptors[impl + 2].Item2 == ScipSuffix.TypeParameter ? impl + 2 : -1;
            implTrait = traitAt > 0 ? StripGenerics(descriptors[traitAt].Item1) : null;
            var rest = descriptors.Skip(traitAt > 0 ? traitAt + 1 : impl + 2).ToList();
            var selfSymbol = symbol[..starts[impl]] + Escape(self) + "#";
            descriptors = [.. descriptors.Take(impl), (self, ScipSuffix.Type), .. rest];
            parent = rest.Count > 0 ? selfSymbol : parent;
        }

        return new ScipSymbol(fields[0], fields[2], descriptors, parent, implTrait);
    }

    private static string StripGenerics(string name) => name.IndexOf('<') is var lt and > 0 ? name[..lt] : name;

    private static string Escape(string name) =>
        name.All(c => char.IsLetterOrDigit(c) || c is '_' or '$' or '+' or '-') ? name : "`" + name.Replace("`", "``") + "`";

    private static string? ReadName(string symbol, ref int i)
    {
        if (symbol[i] == '`')
        {
            var sb = new StringBuilder();
            i++;
            while (i < symbol.Length)
            {
                if (symbol[i] == '`')
                {
                    if (i + 1 < symbol.Length && symbol[i + 1] == '`')
                    {
                        sb.Append('`');
                        i += 2;
                        continue;
                    }

                    i++;
                    return sb.ToString();
                }

                sb.Append(symbol[i++]);
            }

            return null;
        }

        var start = i;
        while (i < symbol.Length && (char.IsLetterOrDigit(symbol[i]) || symbol[i] is '_' or '+' or '-' or '$'))
        {
            i++;
        }

        return i > start ? symbol[start..i] : null;
    }
}
