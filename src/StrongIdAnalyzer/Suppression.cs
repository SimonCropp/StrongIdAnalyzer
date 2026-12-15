// The "not your domain" predicate. Two .editorconfig lists feed it — namespaces and
// assembly names — and every place the analyzer asks "can the user tag this, and should
// its types count as domain types?" goes through IsSuppressed: the SIA002/SIA003 fix-site
// checks, the KnownTags walk, wrapper recognition, and the receiver-type walk that gives
// `child.Id` its covariant tags. One predicate keeps those sites agreeing about what a
// framework or SDK type is.
//
// Both lists use the same syntax: comma-separated, `.`-segmented, trailing `*` for a
// prefix match. Namespace patterns match the symbol's containing-namespace chain; assembly
// patterns match the containing assembly's simple name split on `.`, so `Microsoft.Graph*`
// covers `Microsoft.Graph` and `Microsoft.Graph.Core` without covering `Microsoft.Graphics`.

sealed class Suppression(ImmutableArray<NamePattern> namespaces, ImmutableArray<NamePattern> assemblies)
{
    public const string NamespacesKey = "strongidanalyzer.suppressed_namespaces";
    public const string AssembliesKey = "strongidanalyzer.suppressed_assemblies";

    // Library namespaces whose members we can't realistically tag. Noise for SIA002/SIA003
    // when a tagged id flows into BCL / framework APIs (e.g. logging, serialization,
    // dependency injection, Entity Framework). Users can override via .editorconfig.
    static ImmutableArray<NamePattern> defaultNamespaces =
    [
        new(["System"], true),
        new(["Microsoft"], true)
    ];

    static Suppression @default = new(defaultNamespaces, []);

    // Assembly verdicts are per assembly, not per symbol, so the name split happens once.
    ConcurrentDictionary<IAssemblySymbol, bool> assemblyCache = new(SymbolEqualityComparer.Default);

    // Null means the key is not set; an empty value is an explicit "disable this list".
    public static Suppression Create(string? rawNamespaces, string? rawAssemblies)
    {
        if (rawNamespaces is null && rawAssemblies is null)
        {
            return @default;
        }

        var namespaces = rawNamespaces is null ? defaultNamespaces : Parse(rawNamespaces);
        var assemblies = rawAssemblies is null ? [] : Parse(rawAssemblies);
        return new(namespaces, assemblies);
    }

    // Comma-separated list; an explicit empty value disables that list entirely.
    static ImmutableArray<NamePattern> Parse(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        var builder = ImmutableArray.CreateBuilder<NamePattern>();
        foreach (var entry in raw.Split(','))
        {
            var trimmed = entry.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            var isWildcard = trimmed[^1] == '*';
            var prefix = isWildcard ? trimmed[..^1] : trimmed;

            // `Ext.*` is the spelling everyone reaches for, and splitting it on `.` left
            // a trailing empty segment that no namespace chain can ever match — so the
            // list silently covered nothing. Read it as `Ext*`.
            prefix = prefix.TrimEnd('.');

            ImmutableArray<string> segments = prefix.Length == 0
                ? []
                : [.. prefix.Split('.')];
            builder.Add(new(segments, isWildcard));
        }

        return builder.ToImmutable();
    }

    public bool IsSuppressed(ISymbol symbol) =>
        MatchesNamespace(symbol.ContainingNamespace, wildcardOnly: false) ||
        IsAssemblySuppressed(symbol.ContainingAssembly);

    // True when every type in `ns`, in the namespaces below it and nested in either is
    // suppressed, so a walk over all types can skip the subtree without opening it. A
    // wildcard pattern that covers `ns` covers everything below it too. An exact pattern
    // does not count: it suppresses the types directly in its namespace, not the ones in
    // a child. A namespace of one assembly takes that assembly's verdict; one merged
    // across the compilation's assemblies has no single assembly to ask.
    public bool SuppressesAllUnder(INamespaceSymbol ns) =>
        MatchesNamespace(ns, wildcardOnly: true) ||
        (ns.NamespaceKind != NamespaceKind.Compilation &&
         IsAssemblySuppressed(ns.ContainingAssembly));

    // Matches a namespace against the pre-parsed patterns by walking its chain
    // segment-wise — no ToDisplayString, no string concatenation. For a symbol, `ns` is
    // its containing namespace.
    bool MatchesNamespace(INamespaceSymbol? ns, bool wildcardOnly)
    {
        if (namespaces.IsEmpty)
        {
            return false;
        }

        if (ns is null || ns.IsGlobalNamespace)
        {
            return false;
        }

        var depth = 0;
        for (var walker = ns; walker is {IsGlobalNamespace: false}; walker = walker.ContainingNamespace)
        {
            depth++;
        }

        foreach (var pattern in namespaces)
        {
            if (wildcardOnly && !pattern.IsWildcard)
            {
                continue;
            }

            var segments = pattern.Segments;
            var segmentCount = segments.Length;

            // Bare `*` — empty prefix with wildcard — matches any namespace.
            if (segmentCount == 0)
            {
                if (pattern.IsWildcard)
                {
                    return true;
                }

                continue;
            }

            if (pattern.IsWildcard ? depth < segmentCount : depth != segmentCount)
            {
                continue;
            }

            // Skip inner segments so `cursor` is the innermost segment of the pattern's
            // root-rooted prefix, then walk outward comparing segment-by-segment.
            var cursor = ns;
            for (var i = 0; i < depth - segmentCount; i++)
            {
                cursor = cursor!.ContainingNamespace;
            }

            var matched = true;
            for (var i = segmentCount - 1; i >= 0; i--)
            {
                if (cursor!.Name != segments[i])
                {
                    matched = false;
                    break;
                }

                cursor = cursor.ContainingNamespace;
            }

            if (matched)
            {
                return true;
            }
        }

        return false;
    }

    bool IsAssemblySuppressed(IAssemblySymbol? assembly)
    {
        if (assemblies.IsEmpty ||
            assembly is null)
        {
            return false;
        }

        if (assemblyCache.TryGetValue(assembly, out var cached))
        {
            return cached;
        }

        var verdict = MatchesAssembly(assembly.Name.Split('.'));
        assemblyCache.TryAdd(assembly, verdict);
        return verdict;
    }

    // Same rules as the namespace walk, over an assembly name's `.` segments: a wildcard
    // pattern matches when its segments are a leading run of the name's, an exact pattern
    // when they are the whole name.
    bool MatchesAssembly(string[] nameSegments)
    {
        foreach (var pattern in assemblies)
        {
            var segments = pattern.Segments;
            var segmentCount = segments.Length;

            if (segmentCount == 0)
            {
                if (pattern.IsWildcard)
                {
                    return true;
                }

                continue;
            }

            if (pattern.IsWildcard ? nameSegments.Length < segmentCount : nameSegments.Length != segmentCount)
            {
                continue;
            }

            var matched = true;
            for (var i = 0; i < segmentCount; i++)
            {
                if (nameSegments[i] != segments[i])
                {
                    matched = false;
                    break;
                }
            }

            if (matched)
            {
                return true;
            }
        }

        return false;
    }
}
