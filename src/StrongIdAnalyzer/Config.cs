// Per-compilation analysis state: the resolved .editorconfig options plus the caches
// that let repeated tag lookups reuse work across every operation in the compilation.
// Constructed once per CompilationStartAction and passed by value to each analysis
// entry point — the reference-typed cache fields are shared, so copies stay coherent.
//
// Deliberately knows nothing about tag resolution itself. `knownTags` arrives as an
// already-built Lazy so the computation stays with the analyzer that understands what
// a tag is, while this type only owns when it runs and who shares the result. The same
// goes for `wrappers` and `externalIds`: both are constructed before this struct because
// the known-tags computation needs them too.

readonly struct Config(
    Suppression suppression,
    bool inferSuffixTags,
    WrapperTypes wrappers,
    ExternalIds externalIds,
    GenericTag genericTag,
    Compilation compilation,
    Lazy<TagIndex> knownTags)
{
    public Suppression Suppression { get; } = suppression;
    public bool InferSuffixTags { get; } = inferSuffixTags;
    public Compilation Compilation { get; } = compilation;

    // `[assembly: ExternalId(...)]` mappings for members the user does not own. Consulted
    // before every other source of tags; empty for most compilations.
    public ExternalIds ExternalIds { get; } = externalIds;

    // Whether `[Id<X>]` would compile at a position, which decides how a message renders a
    // tag. One for the compilation, with its answers kept, since every Config asks the same.
    public GenericTag GenericTag { get; } = genericTag;

    // Opt-in wrapper-type recognition (`strongidanalyzer.infer_wrapper_ids`) with its
    // per-type cache. Disabled instances answer false to everything.
    public WrapperTypes Wrappers { get; } = wrappers;

    // Every tag observed in the source compilation — convention-derived and explicit.
    // Computed on the first suffix-inference attempt and shared for the rest of the
    // compilation. Thread-safe via Lazy<T>'s default publication mode.
    public Lazy<TagIndex> KnownTags { get; } = knownTags;

    // Tag-to-ancestor-name cache. Keyed by a tag string; value is the union of base-type
    // and interface names for every type in the compilation whose simple name equals
    // the tag. Computed lazily and shared across all comparisons in the same compilation.
    public ConcurrentDictionary<string, ImmutableArray<string>> AncestorTagCache { get; } =
        new(StringComparer.Ordinal);

    // Simple type name → matching types, source assembly and references alike, minus the
    // suppressed ones. Feeds ancestor widening; built on first use so a compilation that
    // never widens never pays for it.
    public Lazy<Dictionary<string, ImmutableArray<INamedTypeSymbol>>> TypesByName { get; } =
        new(() => TypeEnumeration.BuildNameMap(compilation, suppression));

    // Per-assembly tag index loaded lazily from [assembly: StrongIdIndex(...)].
    // When a referenced assembly ships an index, per-symbol tag lookups skip the
    // inheritance walk entirely — a hit returns the pre-resolved tag set directly.
    // Null entries mean "this assembly has no index, fall back to the walk".
    public ConcurrentDictionary<IAssemblySymbol, Dictionary<ISymbol, ImmutableArray<string>>?> IndexCache { get; } =
        new(SymbolEqualityComparer.Default);

    // Resolved tags per symbol, kept for the compilation: what a declaration carries
    // (GetIdWithInheritance), what a call returns (GetReturnInfo), and what a member read
    // through a given static receiver type carries (GetMemberAccessInfo). Each is a walk of
    // override chains and interfaces that the same symbols would otherwise repeat at every
    // call site.
    public ConcurrentDictionary<ISymbol, IdInfo> SymbolInfos { get; } =
        new(SymbolEqualityComparer.Default);

    public ConcurrentDictionary<IMethodSymbol, IdInfo> ReturnInfos { get; } =
        new(SymbolEqualityComparer.Default);

    public ConcurrentDictionary<(ISymbol Member, ITypeSymbol? Receiver), IdInfo> MemberAccessInfos { get; } =
        new(MemberReceiverComparer.Instance);

    // Member body (the syntax of its root operation) → every local written somewhere other
    // than its declarator's initializer. Decides whether the initializer still describes
    // a local at a later read. Built in one walk of the body, so a method with many locals
    // pays for that walk once rather than once per local.
    public ConcurrentDictionary<SyntaxNode, HashSet<ILocalSymbol>> WrittenLocals { get; } = new();

    // Foreach loop variable → element tags, populated by the loop analysis action and
    // consulted in GetAccessInfo for ILocalReferenceOperation. Separate from the
    // normal symbol resolution path because locals don't support attributes in C#,
    // so the tag is inferred from the collection being iterated.
    public ConcurrentDictionary<ILocalSymbol, ImmutableArray<string>> LocalBindings { get; } =
        new(SymbolEqualityComparer.Default);

    sealed class MemberReceiverComparer : IEqualityComparer<(ISymbol Member, ITypeSymbol? Receiver)>
    {
        public static MemberReceiverComparer Instance { get; } = new();

        public bool Equals((ISymbol Member, ITypeSymbol? Receiver) x, (ISymbol Member, ITypeSymbol? Receiver) y) =>
            SymbolEqualityComparer.Default.Equals(x.Member, y.Member) &&
            SymbolEqualityComparer.Default.Equals(x.Receiver, y.Receiver);

        public int GetHashCode((ISymbol Member, ITypeSymbol? Receiver) key)
        {
            var hash = SymbolEqualityComparer.Default.GetHashCode(key.Member);
            if (key.Receiver is null)
            {
                return hash;
            }

            return unchecked(hash * 31 + SymbolEqualityComparer.Default.GetHashCode(key.Receiver));
        }
    }
}
