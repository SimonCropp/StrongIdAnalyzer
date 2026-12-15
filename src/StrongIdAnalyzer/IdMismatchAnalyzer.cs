namespace StrongIdAnalyzer;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public class IdMismatchAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        Rules.All;

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterCompilationStartAction(start =>
        {
            // IdAttribute and UnionIdAttribute are source-generated as internal per
            // assembly, so the same metadata name can resolve to distinct symbols across
            // compilations (and Compilation.GetTypeByMetadataName returns null under
            // ambiguity). Matching attributes by fully-qualified name instead of symbol
            // identity keeps cross-assembly usage working — e.g. messages assembly tags
            // a property with [Id("Customer")] and the consumer assembly assigns it.
            // .editorconfig options are per tree, so each action takes the Config for the
            // tree it is analysing (see Configs).
            var externalIds = ExternalIds.Read(start.Compilation);
            var genericTag = new GenericTag(start.Compilation);
            var configs = new Configs(
                start.Options.AnalyzerConfigOptionsProvider,
                start.Compilation,
                externalIds,
                genericTag);

            start.RegisterOperationAction(
                _ => AnalyzeArgument(_, configs.For(_.Operation.Syntax.SyntaxTree)),
                OperationKind.Argument);
            start.RegisterOperationAction(
                _ => AnalyzeSimpleAssignment(_, configs.For(_.Operation.Syntax.SyntaxTree)),
                OperationKind.SimpleAssignment);
            start.RegisterOperationAction(
                _ => AnalyzePropertyInitializer(_, configs.For(_.Operation.Syntax.SyntaxTree)),
                OperationKind.PropertyInitializer);
            start.RegisterOperationAction(
                _ => AnalyzeFieldInitializer(_, configs.For(_.Operation.Syntax.SyntaxTree)),
                OperationKind.FieldInitializer);
            start.RegisterOperationAction(
                _ => AnalyzeBinaryOperator(_, configs.For(_.Operation.Syntax.SyntaxTree)),
                OperationKind.Binary);
            start.RegisterOperationAction(
                _ => AnalyzeLoop(_, configs.For(_.Operation.Syntax.SyntaxTree)),
                OperationKind.Loop);

            // Track convention-derived Id names across the whole compilation so we can
            // report ambiguity (SIA004) and redundant [Id] attributes (SIA005) at end.
            // Only the `Id`-property-on-type rule feeds the ambiguity map — the `XxxId`
            // rule never participates because property-name collisions across types are
            // the intended matching behavior (e.g. `Order.CustomerId` and `Invoice.CustomerId`
            // both referring to the same Customer tag).
            var ambiguity = new ConcurrentDictionary<
                string,
                ConcurrentBag<ISymbol>>(StringComparer.Ordinal);
            var redundantCandidates = new ConcurrentBag<
                (ISymbol Symbol, string Value, RedundancyReason Reason, SyntaxReference Reference, bool JoinsAmbiguity)>();

            start.RegisterSymbolAction(
                _ => CollectConvention(_, configs.For(_.Symbol), ambiguity, redundantCandidates),
                SymbolKind.Property,
                SymbolKind.Field,
                SymbolKind.Parameter);

            start.RegisterSymbolAction(
                _ => AnalyzeSingletonUnion(_, genericTag),
                SymbolKind.Property,
                SymbolKind.Field,
                SymbolKind.Parameter,
                SymbolKind.Method);

            start.RegisterSymbolAction(
                AnalyzeEmptyTag,
                SymbolKind.Property,
                SymbolKind.Field,
                SymbolKind.Parameter,
                SymbolKind.Method);

            start.RegisterSyntaxNodeAction(
                _ => AnalyzeStringTagNamingType(_, genericTag),
                SyntaxKind.Attribute);

            start.RegisterCompilationEndAction(end =>
            {
                ReportConventionDiagnostics(end, ambiguity, redundantCandidates);
                ValidateExternalIds(end, externalIds);
            });
        });
    }

    // SIA007: `[Id("")]`, `[Id(" ")]`, `[UnionId("")]`, `[UnionId("", "Customer")]`,
    // and `[UnionId()]` are all semantically meaningless — an empty/whitespace tag
    // can never identify a domain type. Fires at Error severity so the build
    // breaks; there is no codefix because the user's intent isn't recoverable
    // from an empty string.
    static void AnalyzeEmptyTag(SymbolAnalysisContext context)
    {
        foreach (var attribute in context.Symbol.GetAttributes())
        {
            CheckEmptyTag(context, attribute);
        }

        if (context.Symbol is IMethodSymbol method)
        {
            foreach (var attribute in method.GetReturnTypeAttributes())
            {
                CheckEmptyTag(context, attribute);
            }
        }
    }

    static void CheckEmptyTag(SymbolAnalysisContext context, AttributeData attribute)
    {
        if (attribute.IsNamed(IdAttributeExtensions.IdMetadataName))
        {
            // Generic `[Id<T>]` can't have an empty tag — the type argument binds
            // at compile time. Only the string-arg constructor needs checking.
            // `[Id(null)]` identifies a domain no better than `[Id("")]` does, so it
            // reports the same way rather than slipping through untagged.
            if (attribute.ConstructorArguments.Length > 0 &&
                IsEmptyTag(attribute.ConstructorArguments[0]))
            {
                ReportEmptyTag(context, attribute, "Id");
            }

            return;
        }

        if (!attribute.IsNamed(IdAttributeExtensions.UnionIdMetadataName))
        {
            return;
        }

        if (attribute.ConstructorArguments.Length == 0)
        {
            ReportEmptyTag(context, attribute, "UnionId");
            return;
        }

        var first = attribute.ConstructorArguments[0];
        if (first.Kind != TypedConstantKind.Array)
        {
            return;
        }

        // `[UnionId(null)]` passes null as the array rather than as one option: the
        // constant is null and its Values is uninitialised, so it has to be handled
        // before anything reads `.Length`.
        if (first.IsNull ||
            first.Values.Length == 0)
        {
            ReportEmptyTag(context, attribute, "UnionId");
            return;
        }

        foreach (var element in first.Values)
        {
            if (IsEmptyTag(element))
            {
                ReportEmptyTag(context, attribute, "UnionId");
                return;
            }
        }
    }

    // A tag argument that names no domain: `null`, `""`, or whitespace.
    static bool IsEmptyTag(TypedConstant constant) =>
        constant.IsNull ||
        (constant.Value is string tag && string.IsNullOrWhiteSpace(tag));

    static void ReportEmptyTag(SymbolAnalysisContext context, AttributeData attribute, string attributeName)
    {
        var reference = attribute.ApplicationSyntaxReference;
        if (reference is null)
        {
            return;
        }

        Rules.ReportEmptyTag(context, reference.ToLocation(), attributeName);
    }

    // SIA009: `[Id("ConfigEntry")]` where `ConfigEntry` is a type in scope. `[Id<ConfigEntry>]`
    // carries the same tag but the compiler checks it, so a rename of the type follows it
    // instead of silently leaving the string behind. Only offered when the generic form is
    // emitted (C# 11+) and would compile at this position: exactly one non-generic,
    // non-static type of that name — the same test the fixer's ShouldUseGenericAsync makes.
    //
    // SIA010 is the same for `[UnionId("Customer", "Order")]` → `[UnionId<Customer, Order>]`:
    // every option has to name such a type, and there must be 2–5 of them, because those are
    // the generic arities emitted. A single option is SIA006's to report.
    static void AnalyzeStringTagNamingType(SyntaxNodeAnalysisContext context, GenericTag genericTag)
    {
        var attribute = (AttributeSyntax) context.Node;
        if (attribute.Name is GenericNameSyntax or QualifiedNameSyntax {Right: GenericNameSyntax} ||
            attribute.ArgumentList is not {Arguments.Count: > 0} arguments ||
            arguments.Arguments.Any(_ => _.NameEquals is not null || _.NameColon is not null))
        {
            return;
        }

        if (attribute.SyntaxTree.Options is not CSharpParseOptions {LanguageVersion: >= LanguageVersion.CSharp11})
        {
            return;
        }

        var model = context.SemanticModel;
        var cancel = context.CancellationToken;
        if (model.GetSymbolInfo(attribute, cancel).Symbol is not IMethodSymbol constructor)
        {
            return;
        }

        if (IsIdAttributeType(constructor.ContainingType, IdAttributeExtensions.IdMetadataName))
        {
            if (arguments.Arguments.Count != 1 ||
                model.GetConstantValue(arguments.Arguments[0].Expression, cancel).Value is not string {Length: > 0} value ||
                !genericTag.Compiles(model, attribute.SpanStart, value))
            {
                return;
            }

            Rules.ReportStringTagNamesType(context, attribute.GetLocation(), value, FindAttributeOwner(attribute, model, cancel));
            return;
        }

        if (!IsIdAttributeType(constructor.ContainingType, IdAttributeExtensions.UnionIdMetadataName) ||
            arguments.Arguments.Count is < 2 or > 5)
        {
            return;
        }

        var values = new List<string>(arguments.Arguments.Count);
        foreach (var argument in arguments.Arguments)
        {
            if (model.GetConstantValue(argument.Expression, cancel).Value is not string {Length: > 0} value ||
                !genericTag.Compiles(model, attribute.SpanStart, value))
            {
                return;
            }

            values.Add(value);
        }

        Rules.ReportStringTagsNameTypes(context, attribute.GetLocation(), values, FindAttributeOwner(attribute, model, cancel));
    }

    static bool IsIdAttributeType(INamedTypeSymbol? type, string metadataName) =>
        type is
        {
            ContainingNamespace:
            {
                Name: "StrongIdAnalyzer",
                ContainingNamespace.IsGlobalNamespace: true
            }
        } &&
        type.MetadataName == metadataName;

    static ISymbol? FindAttributeOwner(AttributeSyntax attribute, SemanticModel model, Cancel cancel)
    {
        var owner = attribute.Parent?.Parent;
        if (owner is BaseFieldDeclarationSyntax field)
        {
            owner = field.Declaration.Variables.FirstOrDefault();
        }

        if (owner is null)
        {
            return null;
        }

        return model.GetDeclaredSymbol(owner, cancel);
    }

    static void AnalyzeSingletonUnion(SymbolAnalysisContext context, GenericTag genericTag)
    {
        CheckSingletonUnion(context, context.Symbol.GetAttributes(), genericTag);

        // `[return: UnionId("Order")]` is the same redundancy as the one on a property,
        // and carries the same fix — it just lives on a different attribute list, the
        // one AnalyzeEmptyTag already reads.
        if (context.Symbol is IMethodSymbol method)
        {
            CheckSingletonUnion(context, method.GetReturnTypeAttributes(), genericTag);
        }
    }

    static void CheckSingletonUnion(SymbolAnalysisContext context, ImmutableArray<AttributeData> attributes, GenericTag genericTag)
    {
        foreach (var attribute in attributes)
        {
            if (!attribute.IsNamed(IdAttributeExtensions.UnionIdMetadataName))
            {
                continue;
            }

            var options = attribute.ExtractUnionOptions();
            // Only the exact singleton case is redundant. Empty `[UnionId()]`
            // is a different shape of user error — "has only one option" would
            // lie, and the codefix would emit `[Id("")]`, which is worse than
            // staying silent.
            if (options.Length != 1)
            {
                return;
            }

            var reference = attribute.ApplicationSyntaxReference;
            if (reference is null)
            {
                return;
            }

            Rules.ReportSingletonUnion(context, genericTag, reference.ToLocation(), options[0]);
            return;
        }
    }

    static void CollectConvention(
        SymbolAnalysisContext context,
        Config config,
        ConcurrentDictionary<string, ConcurrentBag<ISymbol>> ambiguity,
        ConcurrentBag<(ISymbol Symbol, string Value, RedundancyReason Reason, SyntaxReference Reference, bool JoinsAmbiguity)> redundantCandidates)
    {
        var symbol = context.Symbol;
        if (symbol.DeclaringSyntaxReferences.IsEmpty)
        {
            return;
        }

        // A wrapper-derived tag beats the naming convention in the resolver, so it is
        // what "the tag without this attribute" means here too. It never feeds the
        // ambiguity map: the tag comes from the type, not the containing type's name.
        var hasWrapperTag = config.Wrappers.TryGetSymbolTag(symbol, receiverType: null, out var wrapperTag);
        if (!TryGetConventionName(symbol, out var conventionName, out var fromContainingType) &&
            !hasWrapperTag)
        {
            return;
        }

        // Multi-declarator fields (`[Id("Customer")] Guid CustomerId, OrderId;`)
        // share the attribute across all declarators. SIA005 would fire only on
        // the declarator whose convention matches the tag, and removing the
        // shared attribute silently changes what the unflagged declarator means
        // — OrderId would flip from the explicit "Customer" tag to its
        // convention-inferred "Order". Skip the whole group rather than produce
        // a fix that breaks its sibling.
        if (symbol is IFieldSymbol &&
            symbol.DeclaringSyntaxReferences[0].GetSyntax(context.CancellationToken)
                is VariableDeclaratorSyntax {Parent: VariableDeclarationSyntax {Variables.Count: > 1}})
        {
            return;
        }

        var explicitAttribute = symbol.GetExplicitIdAttribute();
        var hasAnyIdFamily = symbol.HasAnyIdFamilyAttribute();

        // Only the containing-type-named rule (`public Guid Id`) feeds ambiguity tracking,
        // and only for members on the assembly's API surface. SIA004 is an error about two
        // domains laying claim to one tag where values can actually cross between them; a
        // `private readonly Guid _id` is an implementation detail, and since the field rule
        // reads `_id` as `Id`, counting those would fail the build for any two same-named
        // classes in different namespaces — `Billing.Handler` and `Shipping.Handler` with a
        // private id field each. They keep their naming-rule tag; they just don't collide.
        var joinsAmbiguity = fromContainingType &&
                             !hasWrapperTag &&
                             symbol.DeclaredAccessibility == Accessibility.Public;

        // Any explicit Id-family attribute ([Id] or [UnionId]) opts out — it resolves the
        // ambiguity that SIA004 would otherwise complain about.
        if (joinsAmbiguity && !hasAnyIdFamily)
        {
            ambiguity
                .GetOrAdd(conventionName, _ => [])
                .Add(symbol);
        }

        if (explicitAttribute is null)
        {
            return;
        }

        var explicitValue = explicitAttribute.GetValue();
        if (explicitValue is null)
        {
            return;
        }

        if (TagWithoutAttribute(symbol, config, explicitValue, conventionName, hasWrapperTag, wrapperTag) is not { } effective ||
            !string.Equals(explicitValue, effective.Tag, StringComparison.Ordinal))
        {
            return;
        }

        var syntaxRef = explicitAttribute.ApplicationSyntaxReference;
        if (syntaxRef is null)
        {
            return;
        }

        redundantCandidates.Add((symbol, effective.Tag, effective.Reason, syntaxRef, joinsAmbiguity));
    }

    // The single tag `symbol` would resolve to with its explicit attribute deleted, or
    // null when that would not be one definite tag. SIA005 means "deleting this attribute
    // leaves the same tag behind", so this has to run GetIdWithInheritance's precedence
    // exactly: an external mapping, then an attribute inherited from a base or interface
    // member, then the record primary-constructor parameter, then the wrapper type, then
    // opt-in suffix inference, then the whole-name rule. Comparing against the naming rule
    // alone called an override's `[Id("Customer")]` redundant while the base declared
    // `[Id("Client")]`, and removing it silently retagged the parameter.
    //
    // The suffix probe runs against the index minus this attribute's own tag: an explicit
    // attribute contributes to KnownTags, so matching against the whole index would let
    // the attribute vouch for the very candidate it is being compared with.
    //
    // Returns which step supplied the tag as well, so the message can say why the attribute
    // is redundant rather than always blaming the naming convention.
    static (string Tag, RedundancyReason Reason)? TagWithoutAttribute(
        ISymbol symbol,
        Config config,
        string explicitValue,
        string conventionName,
        bool hasWrapperTag,
        string wrapperTag)
    {
        if (config.ExternalIds.TryGetSymbolTags(symbol, receiverType: null, out var external))
        {
            return Because(OnlyTag(external), RedundancyReason.External);
        }

        var inherited = InheritedId(symbol, out var fromRecordParameter);
        if (inherited.State == IdState.Present)
        {
            var reason = fromRecordParameter ? RedundancyReason.RecordParameter : RedundancyReason.Inherited;
            return Because(OnlyTag(inherited.Tags), reason);
        }

        if (hasWrapperTag)
        {
            return (wrapperTag, RedundancyReason.Wrapper);
        }

        if (config.InferSuffixTags &&
            SuffixInference.TryMatch(
                symbol.ConventionName(),
                config.KnownTags.Value.Without(explicitValue),
                out var suffixTag))
        {
            return (suffixTag, RedundancyReason.Convention);
        }

        if (conventionName.Length == 0)
        {
            return null;
        }

        return (conventionName, RedundancyReason.Convention);
    }

    static (string Tag, RedundancyReason Reason)? Because(string? tag, RedundancyReason reason)
    {
        if (tag is null)
        {
            return null;
        }

        return (tag, reason);
    }

    // Tags a member would still carry from somewhere other than its own attribute:
    // an override / interface-implementation chain, or — for a record's synthesized
    // property — the primary-constructor parameter the compiler left the attribute on.
    //
    // Deliberately one-way. A parameter does resolve a `[property: Id]` from its
    // synthesized property (GetIdWithInheritance), but that must not count here: with
    // `[Id("X")][property: Id("X")]` each half would vouch for the other, SIA005 would
    // call both redundant, and fixing both would strip the tag. The parameter is the
    // attribute's default target, so it is the half that stays.
    static IdInfo InheritedId(ISymbol symbol, out bool fromRecordParameter)
    {
        fromRecordParameter = false;
        if (symbol is IParameterSymbol parameter)
        {
            return GetParameterIdFromHierarchy(parameter);
        }

        if (symbol is not IPropertySymbol property)
        {
            return IdInfo.NotPresent;
        }

        var fromHierarchy = GetPropertyIdFromHierarchy(property);
        if (fromHierarchy.State == IdState.Present)
        {
            return fromHierarchy;
        }

        if (property.FindRecordPrimaryParameter() is { } recordParameter)
        {
            var fromParameter = GetIdFromAttributes(recordParameter.GetAttributes());
            fromRecordParameter = fromParameter.State == IdState.Present;
            return fromParameter;
        }

        return IdInfo.NotPresent;
    }

    static string? OnlyTag(ImmutableArray<string> tags)
    {
        if (tags is [var single])
        {
            return single;
        }

        return null;
    }

    static void ReportConventionDiagnostics(
        CompilationAnalysisContext context,
        ConcurrentDictionary<string, ConcurrentBag<ISymbol>> ambiguity,
        ConcurrentBag<(ISymbol Symbol, string Value, RedundancyReason Reason, SyntaxReference Reference, bool JoinsAmbiguity)> redundantCandidates)
    {
        foreach (var entry in ambiguity)
        {
            var distinct = entry.Value
                .Distinct(SymbolEqualityComparer.Default)
                .ToArray();
            if (distinct.Length < 2)
            {
                continue;
            }

            // Two `Id` properties on the same unqualified type name but different
            // original containing types collide. If all entries share one containing
            // type (partials / duplicate notifications), there is no conflict.
            var distinctTypes = distinct
                .Select(ISymbol? (_) => _.ContainingType?.OriginalDefinition)
                .Where(_ => _ is not null)
                .Select(_ => _!)
                .Distinct(SymbolEqualityComparer.Default)
                .Count();
            if (distinctTypes < 2)
            {
                continue;
            }

            foreach (var symbol in distinct)
            {
                var others = distinct
                    .Where(_ => !SymbolEqualityComparer.Default.Equals(_, symbol))
                    .ToList();
                foreach (var reference in symbol.DeclaringSyntaxReferences)
                {
                    Rules.ReportAmbiguousConvention(context, reference.ToLocation(), symbol, others, entry.Key);
                }
            }
        }

        // Dedupe redundant candidates by (symbol, attribute location) — RegisterSymbolAction
        // only fires once per symbol per compilation, but we defensively dedupe in case of
        // partial-declaration edge cases.
        var seen = new HashSet<(ISymbol Symbol, int Position)>(
            new RedundantKeyComparer());
        foreach (var candidate in redundantCandidates)
        {
            if (!seen.Add((candidate.Symbol, candidate.Reference.Span.Start)))
            {
                continue;
            }

            // Deleting the attribute would put this member back into the ambiguity map,
            // so when another type already claims the same conventional name the "fix"
            // trades one warning for two SIA004 errors. The attribute is what keeps the
            // two domains apart — it is not redundant.
            if (candidate.JoinsAmbiguity &&
                ambiguity.TryGetValue(candidate.Value, out var claimants) &&
                ClaimedByAnotherType(claimants, candidate.Symbol))
            {
                continue;
            }

            Rules.ReportRedundant(context, candidate.Reference.ToLocation(), candidate.Symbol, candidate.Value, candidate.Reason);
        }
    }

    static bool ClaimedByAnotherType(ConcurrentBag<ISymbol> claimants, ISymbol symbol)
    {
        var owner = symbol.ContainingType?.OriginalDefinition;
        foreach (var claimant in claimants)
        {
            if (!SymbolEqualityComparer.Default.Equals(claimant.ContainingType?.OriginalDefinition, owner))
            {
                return true;
            }
        }

        return false;
    }

    // SIA008: an [assembly: ExternalId] the analyzer could never apply. Only the
    // compilation's own attributes are checked — a referenced assembly's are not
    // editable from here. A missing member is the `nameof`-less typo case; an empty id
    // list is the [Id("")] case for this attribute.
    static void ValidateExternalIds(CompilationAnalysisContext context, ExternalIds externalIds)
    {
        foreach (var entry in externalIds.SourceEntries)
        {
            var location = entry.Attribute.ApplicationSyntaxReference?.ToLocation() ?? Location.None;
            if (!HasPropertyOrField(entry.Type, entry.Member))
            {
                Rules.ReportExternalIdMemberMissing(context, location, entry.Type.Name, entry.Member);
                continue;
            }

            if (entry.Tags.IsEmpty)
            {
                Rules.ReportExternalIdEmptyTag(context, location, entry.Type.Name, entry.Member);
            }
        }
    }

    static bool HasPropertyOrField(INamedTypeSymbol type, string member)
    {
        if (member.Length == 0)
        {
            return false;
        }

        for (var current = type; current is not null; current = current.BaseType)
        {
            foreach (var candidate in current.GetMembers(member))
            {
                if (candidate is IPropertySymbol {IsIndexer: false} or IFieldSymbol)
                {
                    return true;
                }
            }
        }

        foreach (var iface in type.AllInterfaces)
        {
            foreach (var candidate in iface.GetMembers(member))
            {
                if (candidate is IPropertySymbol {IsIndexer: false})
                {
                    return true;
                }
            }
        }

        return false;
    }

    sealed class RedundantKeyComparer : IEqualityComparer<(ISymbol Symbol, int Position)>
    {
        public bool Equals((ISymbol Symbol, int Position) x, (ISymbol Symbol, int Position) y) =>
            x.Position == y.Position &&
            SymbolEqualityComparer.Default.Equals(x.Symbol, y.Symbol);

        public int GetHashCode((ISymbol Symbol, int Position) obj) =>
            unchecked(SymbolEqualityComparer.Default.GetHashCode(obj.Symbol) * 397 ^ obj.Position);
    }

    // Convention mapping:
    //   - property/field named "Id"       -> containing type's metadata name (ignoring namespace and parent)
    //   - property/field/parameter named "<Xxx>Id" -> "<Xxx>" (first char uppercased, so
    //     camelCase parameters like `orderId` match the PascalCase tag of `OrderId`)
    // Field names run through ConventionName first, so the underscore prefix a field
    // conventionally carries is not part of what either rule sees — `_id` behaves as
    // `Id`, `_customerId` as `CustomerId`.
    // The `Id` rule does not apply to parameters — a bare `id` has no containing-type
    // equivalent, and this keeps method signatures' inferred tags purely name-driven.
    // `fromContainingType` is true only when the `Id` rule fired; that's the one that can
    // produce cross-type ambiguity (two distinct `Ns1.Order` and `Ns2.Order` both claiming
    // "Order"). The `<Xxx>Id` rule uses only the identifier name and is unambiguous by
    // design.
    static bool TryGetConventionName(ISymbol symbol, out string conventionName, out bool fromContainingType)
    {
        conventionName = "";
        fromContainingType = false;

        string name;
        INamedTypeSymbol? containingType;
        var allowIdRule = true;

        switch (symbol)
        {
            case IPropertySymbol property:
                if (property.IsIndexer)
                {
                    return false;
                }

                name = property.Name;
                containingType = property.ContainingType;

                // Anonymous-type properties can't carry [Id]. The `Id` rule (containing-type
                // name) on an anon type would map to the synthesized `<>f__AnonymousType*`
                // name, which is meaningless as a tag — disable it. The `XxxId` rule is
                // purely name-based, so it still applies and lets values read OUT of an anon
                // property carry their conventional tag (e.g. `extract.CustomerId` flowing
                // into a `[Id("Customer")]` target). Writes INTO anon properties are
                // separately silenced in Report — no fix site exists on the anon side.
                if (containingType is {IsAnonymousType: true})
                {
                    allowIdRule = false;
                }

                break;
            case IFieldSymbol field:
                if (field.IsImplicitlyDeclared)
                {
                    return false;
                }

                name = field.ConventionName();
                containingType = field.ContainingType;
                break;
            case IParameterSymbol parameter:
                name = parameter.Name;
                containingType = null;
                allowIdRule = false;
                break;
            default:
                return false;
        }

        if (allowIdRule && name == "Id")
        {
            if (containingType is null || containingType.Name.Length == 0)
            {
                return false;
            }

            conventionName = containingType.Name;
            fromContainingType = true;
            return true;
        }

        if (name.Length > 2 && name.EndsWith("Id", StringComparison.Ordinal))
        {
            var prefix = name.Substring(0, name.Length - 2);
            if (char.IsLower(prefix[0]))
            {
                prefix = char.ToUpperInvariant(prefix[0]) + prefix.Substring(1);
            }

            conventionName = prefix;
            return true;
        }

        return false;
    }

    static bool TryGetConventionName(ISymbol symbol, out string conventionName) =>
        TryGetConventionName(symbol, out conventionName, out _);

    const string indexAttributeMetadataName = "StrongIdIndexAttribute";

    // Looks up pre-resolved tags for `symbol` in the containing-assembly index, if one
    // was shipped. A hit returns the full tag set; callers can skip the usual override /
    // interface / convention walk entirely. Returns false when the symbol is in the
    // source assembly (no cross-assembly walk to skip) or the containing assembly has
    // no index attribute.
    static bool TryGetFromIndex(ISymbol symbol, Config config, out ImmutableArray<string> tags)
    {
        tags = default;
        var assembly = symbol.ContainingAssembly;
        if (assembly is null ||
            SymbolEqualityComparer.Default.Equals(assembly, config.Compilation.Assembly))
        {
            return false;
        }

        // Manual TryGetValue/TryAdd avoids the closure allocation that GetOrAdd(key, lambda)
        // would make per call — Compilation would be captured every time.
        if (!config.IndexCache.TryGetValue(assembly, out var index))
        {
            index = LoadIndex(assembly, config.Compilation);
            config.IndexCache.TryAdd(assembly, index);
        }

        return index is not null && index.TryGetValue(symbol, out tags);
    }

    // Reads [assembly: StrongIdIndex("...")] and pre-resolves every "DocId=Tag1,Tag2;..."
    // entry into an ISymbol → tags map. Parameter DocIds use a custom "M:...::paramName"
    // form since Roslyn has no native parameter DocId. Returns null when the assembly
    // has no index attribute; callers treat that as "fall back to the walk".
    static Dictionary<ISymbol, ImmutableArray<string>>? LoadIndex(IAssemblySymbol assembly, Compilation compilation)
    {
        foreach (var attribute in assembly.GetAttributes())
        {
            if (!attribute.IsNamed(indexAttributeMetadataName))
            {
                continue;
            }

            if (attribute.ConstructorArguments.Length == 0 ||
                attribute.ConstructorArguments[0].Value is not string encoded)
            {
                return null;
            }

            var dict = new Dictionary<ISymbol, ImmutableArray<string>>(SymbolEqualityComparer.Default);
            foreach (var entry in encoded.Split(';'))
            {
                if (entry.Length == 0)
                {
                    continue;
                }

                var eq = entry.IndexOf('=');
                if (eq < 0)
                {
                    continue;
                }

                var rawKey = entry.Substring(0, eq);
                var rawValue = entry.Substring(eq + 1);

                var symbol = ResolveIndexSymbol(rawKey, compilation);
                if (symbol is null)
                {
                    continue;
                }

                ImmutableArray<string> tags = rawValue.Length == 0
                    ? []
                    : [.. rawValue.Split(',')];
                dict[symbol] = tags;
            }

            return dict;
        }

        return null;
    }

    static ISymbol? ResolveIndexSymbol(string key, Compilation compilation)
    {
        var sep = key.IndexOf("::", StringComparison.Ordinal);
        if (sep < 0)
        {
            return DocumentationCommentId.GetFirstSymbolForDeclarationId(key, compilation);
        }

        var methodId = key[..sep];
        var paramName = key[(sep + 2)..];
        if (DocumentationCommentId.GetFirstSymbolForDeclarationId(methodId, compilation)
            is not IMethodSymbol method)
        {
            return null;
        }

        foreach (var parameter in method.Parameters)
        {
            if (parameter.Name == paramName)
            {
                return parameter;
            }
        }

        return null;
    }

    // Widens a source tag set to include ancestor type names. For every tag that resolves
    // to one or more types in the compilation, adds the names of all base classes (up to
    // but not including System.Object) and all implemented interfaces. Tags that don't
    // resolve to any type are left as-is — exact-match only, same as before.
    //
    // Source-only widening models covariance: a value tagged `ProgramBill` flows into a
    // target tagged `ProgramBillBase` because the derived id IS a base id. The reverse
    // still fails because the target isn't widened. Equality comparisons widen both sides
    // because equality is symmetric.
    static IdInfo Widen(IdInfo info, Config config)
    {
        if (info.State != IdState.Present ||
            info.Tags.IsDefaultOrEmpty)
        {
            return info;
        }

        ImmutableArray<string>.Builder? additions = null;
        HashSet<string>? seen = null;

        foreach (var tag in info.Tags)
        {
            var ancestors = GetAncestorTags(tag, config);
            if (ancestors.IsDefaultOrEmpty)
            {
                continue;
            }

            if (additions is null)
            {
                additions = ImmutableArray.CreateBuilder<string>();
                seen = [with(info.Tags, StringComparer.Ordinal)];
            }

            foreach (var ancestor in ancestors)
            {
                if (seen!.Add(ancestor))
                {
                    additions.Add(ancestor);
                }
            }
        }

        if (additions is null || additions.Count == 0)
        {
            return info;
        }

        return IdInfo.Present([.. info.Tags, .. additions]);
    }

    static ImmutableArray<string> GetAncestorTags(string tag, Config config)
    {
        if (config.AncestorTagCache.TryGetValue(tag, out var cached))
        {
            return cached;
        }

        var computed = ComputeAncestorTags(tag, config);
        return config.AncestorTagCache.GetOrAdd(tag, computed);
    }

    // The base-type and interface names of every type in the compilation whose simple
    // name is `tag` — what lets a derived id flow into a base-tagged slot.
    //
    // Suppressed types take no part, on either end. A name the user chose for a domain
    // class is regularly also a framework class: with `System.Diagnostics.Process` in the
    // reference set, "Process" widened to include "Component", and a `Process` id assigned
    // to a `[Id("Component")]` target stopped being reported. `Microsoft.Graph`'s
    // `User : DirectoryObject : Entity` does the same to any domain "User". The same
    // predicate that decides "not the user's domain" everywhere else decides it here.
    static ImmutableArray<string> ComputeAncestorTags(string tag, Config config)
    {
        if (string.IsNullOrEmpty(tag) ||
            !config.TypesByName.Value.TryGetValue(tag, out var types))
        {
            return ImmutableArray<string>.Empty;
        }

        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in types)
        {
            var baseType = type.BaseType;
            while (baseType is not null && baseType.SpecialType != SpecialType.System_Object)
            {
                if (baseType.Name.Length > 0 &&
                    !config.Suppression.IsSuppressed(baseType))
                {
                    result.Add(baseType.Name);
                }

                baseType = baseType.BaseType;
            }

            foreach (var iface in type.AllInterfaces)
            {
                if (iface.Name.Length > 0 &&
                    !config.Suppression.IsSuppressed(iface))
                {
                    result.Add(iface.Name);
                }
            }
        }

        if (result.Count == 0)
        {
            return ImmutableArray<string>.Empty;
        }

        return [.. result];
    }

    static void AnalyzeBinaryOperator(OperationAnalysisContext context, Config config)
    {
        var operation = (IBinaryOperation) context.Operation;
        if (operation.OperatorKind != BinaryOperatorKind.Equals &&
            operation.OperatorKind != BinaryOperatorKind.NotEquals)
        {
            return;
        }

        // Nothing below reports when either side is Unknown, so the second side is only
        // resolved when the first could still matter. The right goes first: `x == null`,
        // `count == 0` and other comparisons with a literal put it there, and a literal
        // is Unknown without walking anything.
        var rightInfo = GetAccessInfo(operation.RightOperand, config);
        if (rightInfo.State == IdState.Unknown)
        {
            return;
        }

        var leftInfo = GetAccessInfo(operation.LeftOperand, config);
        if (leftInfo.State == IdState.Unknown)
        {
            return;
        }

        var leftSymbol = operation.LeftOperand.GetReferencedSymbol();
        var rightSymbol = operation.RightOperand.GetReferencedSymbol();

        // Two wrappers compared as wrappers: C# already resolved the operator against
        // the same wrapper type, so only explicit tags could disagree.
        if (leftInfo.ExplicitTags.IsDefaultOrEmpty &&
            rightInfo.ExplicitTags.IsDefaultOrEmpty &&
            config.Wrappers.TryGet(GetStaticType(operation.LeftOperand), out _) &&
            config.Wrappers.TryGet(GetStaticType(operation.RightOperand), out _))
        {
            return;
        }

        // Equality is symmetric: if the two tag sets share any tag, the values could
        // represent the same identity. Only fire SIA001 when the sets are disjoint.
        if (leftInfo.State == IdState.Present &&
            rightInfo.State == IdState.Present)
        {
            // The common case is that the sets already overlap, and that costs a couple
            // of string comparisons — check it before paying for the ancestor walk.
            if (leftInfo.IntersectsWith(rightInfo))
            {
                return;
            }

            // Equality is symmetric, so widen both sides — a derived id comparing equal
            // to a base id is legitimate (the actual entity might be the derived type).
            var leftWidened = Widen(leftInfo, config);
            var rightWidened = Widen(rightInfo, config);
            if (leftWidened.IntersectsWith(rightWidened))
            {
                return;
            }

            // Equality is symmetric so the left/right → source/target labelling is a
            // convention for the message; the fixer doesn't care which is which, it just
            // needs both declarations and both tags available.
            Rules.ReportMismatch(
                context,
                config.GenericTag,
                operation.Syntax.GetLocation(),
                leftSymbol,
                FixSite(leftSymbol, leftInfo, config),
                leftInfo,
                rightSymbol,
                FixSite(rightSymbol, rightInfo, config),
                rightInfo,
                SuffixRetags(leftSymbol, leftInfo, rightSymbol, rightInfo, symmetric: true, config),
                relation: "is compared with");
            return;
        }

        // One side tagged, other is a user-owned member with no tag: SIA002 on the missing
        // side so the fixer can add [Id("<same value>")] to its declaration. When the
        // untagged side is Unknown (literal, Guid.Empty, local var, method call) no
        // diagnostic fires — those are routine and not a bug.
        if (leftInfo.State == IdState.Present &&
            rightInfo.State == IdState.NotPresent)
        {
            ReportMissingOnBinarySide(context, operation.RightOperand, rightSymbol, leftSymbol, leftInfo, config);
            return;
        }

        if (leftInfo.State == IdState.NotPresent &&
            rightInfo.State == IdState.Present)
        {
            ReportMissingOnBinarySide(context, operation.LeftOperand, leftSymbol, rightSymbol, rightInfo, config);
        }
    }

    static void ReportMissingOnBinarySide(
        OperationAnalysisContext context,
        IOperation untaggedOperand,
        ISymbol? untaggedSymbol,
        ISymbol? taggedSymbol,
        IdInfo taggedInfo,
        Config config)
    {
        // Only fix user-owned declarations. Library members (Guid.Empty etc.) can't carry
        // [Id] so firing here would just be noise.
        if (untaggedSymbol is null ||
            untaggedSymbol.DeclaringSyntaxReferences.IsEmpty)
        {
            return;
        }

        // Anonymous-type members can't carry [Id]; suppress for the same reason as the
        // target-side check in Report.
        if (untaggedSymbol is IPropertySymbol {ContainingType.IsAnonymousType: true})
        {
            return;
        }

        if (HasNoEditableDeclaration(untaggedSymbol))
        {
            return;
        }

        if (config.Suppression.IsSuppressed(untaggedSymbol))
        {
            return;
        }

        Rules.ReportMissingSource(
            context,
            config.GenericTag,
            untaggedOperand.Syntax.GetLocation(),
            untaggedSymbol,
            taggedSymbol,
            taggedInfo,
            relation: "is compared with");
    }

    static void AnalyzeArgument(OperationAnalysisContext context, Config config)
    {
        var argument = (IArgumentOperation) context.Operation;
        var parameter = argument.Parameter;
        if (parameter is null)
        {
            return;
        }

        // `: base(value)` inside a wrapper's own constructor hands the primitive to the
        // base it is built on. The base may be a non-generic hand-rolled `EntityId`
        // recognised under its own tag; the flow is the wrapper's internal plumbing, not
        // a seam between domains.
        if (argument.Parent is IInvocationOperation {Syntax: ConstructorInitializerSyntax} &&
            config.Wrappers.TryGet(context.ContainingSymbol.ContainingType, out _))
        {
            return;
        }

        var targetInfo = GetIdWithInheritance(parameter, config);
        if (IsInertTarget(parameter, targetInfo, config))
        {
            return;
        }

        var sourceSymbol = argument.Value.GetReferencedSymbol();
        var sourceInfo = GetAccessInfo(argument.Value, config);
        if (sourceInfo.State != IdState.Present &&
            targetInfo.State == IdState.Present &&
            parameter.Type.TryGetEnumerableElementType() is not null &&
            argument.Value.Type.TryGetEnumerableElementType() is not null)
        {
            sourceInfo = GetReceiverElementTags(argument.Value, config);
        }

        Report(
            context,
            argument.Value.Syntax.GetLocation(),
            sourceSymbol,
            sourceInfo,
            GetStaticType(argument.Value),
            parameter,
            targetInfo,
            config);
    }

    static ITypeSymbol? GetStaticType(IOperation operation) =>
        operation.Unwrap().Type;

    static void AnalyzeSimpleAssignment(OperationAnalysisContext context, Config config)
    {
        var assignment = (ISimpleAssignmentOperation) context.Operation;
        var targetSymbol = assignment.Target.GetReferencedSymbol();
        if (targetSymbol is null)
        {
            return;
        }

        // Target walks its receiver chain too — `parent.Id = value` carries Parent's
        // receiver context just like a read would, so assignments use the same multi-tag
        // view on both sides.
        var targetInfo = GetAccessInfo(assignment.Target, config);
        if (IsInertTarget(targetSymbol, targetInfo, config))
        {
            return;
        }

        var sourceSymbol = assignment.Value.GetReferencedSymbol();
        var sourceInfo = GetAccessInfo(assignment.Value, config);
        Report(
            context,
            assignment.Value.Syntax.GetLocation(),
            sourceSymbol,
            sourceInfo,
            GetStaticType(assignment.Value),
            targetSymbol,
            targetInfo,
            config);
    }

    static void AnalyzePropertyInitializer(OperationAnalysisContext context, Config config)
    {
        var init = (IPropertyInitializerOperation) context.Operation;
        var sourceSymbol = init.Value.GetReferencedSymbol();
        var sourceInfo = GetAccessInfo(init.Value, config);
        foreach (var property in init.InitializedProperties)
        {
            var targetInfo = GetIdWithInheritance(property, config);
            Report(
                context,
                init.Value.Syntax.GetLocation(),
                sourceSymbol,
                sourceInfo,
                GetStaticType(init.Value),
                property,
                targetInfo,
                config);
        }
    }

    static void AnalyzeFieldInitializer(OperationAnalysisContext context, Config config)
    {
        var init = (IFieldInitializerOperation) context.Operation;
        var sourceSymbol = init.Value.GetReferencedSymbol();
        var sourceInfo = GetAccessInfo(init.Value, config);
        foreach (var field in init.InitializedFields)
        {
            var targetInfo = GetIdWithInheritance(field, config);
            Report(
                context,
                init.Value.Syntax.GetLocation(),
                sourceSymbol,
                sourceInfo,
                GetStaticType(init.Value),
                field,
                targetInfo,
                config);
        }
    }


    // Expression-level resolution. Differs from symbol-only resolution in that a member
    // named `Id` walks the receiver's static-type chain (up to the declaring type) and
    // adds the convention tag for each level — so `child1.Id` carries both "Child1" and
    // "Base" and can flow into parameters tagged either way.
    //
    // An `[Id]` on a collection-typed member (e.g. `[Id("Customer")] IEnumerable<Guid>`)
    // describes its elements, not the collection-as-a-scalar. For scalar-compare
    // contexts (argument/assignment/equality of a whole collection), the scalar tag is
    // suppressed — otherwise passing the collection into a LINQ-shape extension's
    // receiver slot would fire SIA003 against the untagged passthrough parameter.
    // Element-tag consumers (foreach, .First(), lambda binding, chain walks) bypass
    // this path via GetReceiverElementTags so they still see the tag.
    //
    // Locals, untagged invocations and compound expressions are deliberately Unknown —
    // a name cannot vouch for a value. Opt-in wrapper types are the one exception: an
    // expression whose static type is a recognised wrapper carries that wrapper's tag,
    // because the type itself vouches for it. Explicit tags still win; the fallback only
    // replaces Unknown / NotPresent results.
    static IdInfo GetAccessInfo(IOperation operation, Config config)
    {
        var original = operation;
        operation = operation.Unwrap();
        var resolved = ResolveAccessInfo(operation, config);
        if (resolved.State != IdState.Present &&
            config.Wrappers.TryGetExpressionTag(original, operation, out var wrapperTag))
        {
            return IdInfo.Present(wrapperTag);
        }

        return resolved;
    }

    static IdInfo ResolveAccessInfo(IOperation operation, Config config)
    {
        switch (operation)
        {
            case IPropertyReferenceOperation prop:
                // A member read off an anonymous type carries no attribute and at most a
                // name-based convention tag. When the value was projected from a tagged
                // source (`q.Select(_ => new { _.Id }).Single().Id`, or a local bound to a
                // `new { ... }`), trace the member's initializer in the creation and use its
                // tag — strictly more precise than the property name, and the only way a
                // member literally named `Id` recovers a tag at all (its `Id` convention is
                // disabled on anon types). Falls through to the convention path when the
                // initializer can't be traced or is itself untagged.
                if (TryResolveAnonymousMember(prop, config, out var anonInfo))
                {
                    return anonInfo;
                }

                return ResolvePropertyInfo(prop.Property, prop.Instance, prop.Instance?.Type, config);
            case IFieldReferenceOperation field:
                // `field` inside a property's accessors reads as the property itself — see
                // Extensions.ResolveBackingField. Its instance is the implicit `this`, so the
                // receiver walk sees the same type `this.Property` would.
                if (field.Field.ResolveBackingField() is IPropertySymbol backedProperty)
                {
                    return ResolvePropertyInfo(backedProperty, field.Instance, field.Instance?.Type, config);
                }

                if (TryResolveWrapperReceiver(field.Field, field.Instance, config, out var fieldReceiverInfo))
                {
                    return fieldReceiverInfo;
                }

                return SuppressCollectionTag(
                    field.Field.Type,
                    GetMemberAccessInfo(field.Field, field.Instance?.Type, config));
            case IParameterReferenceOperation param:
                if (TryResolveLambdaParameterFromLinq(param, config, out var lambdaInfo))
                {
                    return lambdaInfo;
                }

                // A setter's `value` reads as the property it assigns — see
                // Extensions.ResolveAccessorValue. There is no receiver operation, so the
                // containing type stands in for the implicit `this`.
                if (param.Parameter.ResolveAccessorValue() is IPropertySymbol assignedProperty)
                {
                    var receiverType = assignedProperty.IsStatic ? null : assignedProperty.ContainingType;
                    return ResolvePropertyInfo(assignedProperty, null, receiverType, config);
                }

                return SuppressCollectionTag(
                    param.Parameter.Type,
                    GetIdWithInheritance(param.Parameter, config));
            case ILocalReferenceOperation local:
                if (config.LocalBindings.TryGetValue(local.Local, out var boundTags))
                {
                    return IdInfo.Present(boundTags);
                }

                // `var id = await q.Select(_ => _.Tagged).SingleAsync();` — the
                // local inherits a Present tag from its initializer expression
                // when one is resolvable. Literals / invocations returning an
                // untagged value stay Unknown.
                if (TryResolveLocalInitializer(local, config, out var initInfo))
                {
                    return initInfo;
                }

                return IdInfo.Unknown;
            case IInvocationOperation invocation:
                if (TryResolveLinqElementReturn(invocation, config, out var linqInfo))
                {
                    return linqInfo;
                }

                return SuppressCollectionTag(
                    invocation.Type,
                    GetReturnInfo(invocation.TargetMethod, config));
            case IArrayElementReferenceOperation arrayElement:
                return GetReceiverElementTags(arrayElement.ArrayReference, config);
            default:
                return IdInfo.Unknown;
        }
    }

    // Shared by a property read and by the two accessor symbols that stand for the property
    // (`value`, `field`), so all three resolve through the same receiver walk.
    static IdInfo ResolvePropertyInfo(
        IPropertySymbol property,
        IOperation? instance,
        ITypeSymbol? receiverType,
        Config config)
    {
        if (TryResolveWrapperReceiver(property, instance, config, out var receiverInfo))
        {
            return receiverInfo;
        }

        return SuppressCollectionTag(
            property.Type,
            GetMemberAccessInfo(property, receiverType, config));
    }

    // Unwrapping a wrapper whose receiver carries an explicit tag: `[Id("Payer")] UserId
    // PayerId; Take(PayerId.Value)` means "Payer", not merely "User" — the attribute on the
    // receiver says more than the wrapper type does, and it stays available to the fixer
    // as an explicit tag.
    static bool TryResolveWrapperReceiver(
        ISymbol member,
        IOperation? instance,
        Config config,
        out IdInfo info)
    {
        info = IdInfo.Unknown;
        if (instance is null ||
            !config.Wrappers.IsValueMember(member, instance.Type))
        {
            return false;
        }

        var receiverInfo = GetAccessInfo(instance, config);
        if (receiverInfo.State != IdState.Present ||
            receiverInfo.ExplicitTags.IsDefaultOrEmpty)
        {
            return false;
        }

        info = receiverInfo;
        return true;
    }

    // If the expression's static type is a single-T collection, any tag we read is
    // semantically an element tag — not applicable in scalar contexts.
    static IdInfo SuppressCollectionTag(ITypeSymbol? type, IdInfo info)
    {
        if (info.State != IdState.Present)
        {
            return info;
        }

        if (type.TryGetEnumerableElementType() is not null)
        {
            return IdInfo.Unknown;
        }

        return info;
    }

    // `foreach (var x in collection)` binds the loop variable `x` to the collection's
    // element tag. Locals don't support attributes in C#, so this lookup is the only
    // way tag flows through a foreach. Nested foreach over a tagged source works too
    // because the receiver resolution recurses through element-preserving calls.
    static void AnalyzeLoop(OperationAnalysisContext context, Config config)
    {
        if (context.Operation is not IForEachLoopOperation forEach)
        {
            return;
        }

        var tags = GetReceiverElementTags(forEach.Collection, config);
        if (tags.State != IdState.Present)
        {
            return;
        }

        var loopVar = forEach.LoopControlVariable.ExtractLoopLocal();
        if (loopVar is null)
        {
            return;
        }

        config.LocalBindings.TryAdd(loopVar, tags.Tags);
    }

    // If `param` is a single-parameter LINQ-style lambda (e.g. `Where`, `Select`, `Any`
    // body, or any extension method on IEnumerable<T> accepting a Func<T,...>), and the
    // enclosing invocation's receiver is a collection carrying an element tag, bind the
    // lambda parameter to that element tag. This is what lets
    // `ids.Any(id => id == customerId)` resolve `id` without requiring an attribute on
    // the lambda parameter — attributes aren't even legal inside expression trees
    // (CS8972), so inference is the only way `IQueryable` predicates work.
    //
    // The gate is shape-based rather than name-based: any extension whose first
    // parameter is an IEnumerable<T> / array participates, so third-party helpers like
    // MoreLINQ.ForEach or custom paging extensions flow tags the same way built-in LINQ
    // does. Element-returning calls (First/Single/etc.) are kept on a closed allowlist
    // because their semantic is specific; see TryResolveLinqElementReturn.
    static bool TryResolveLambdaParameterFromLinq(
        IParameterReferenceOperation param,
        Config config,
        out IdInfo info)
    {
        info = IdInfo.Unknown;

        var receiver = param.GetLinqLambdaReceiver();
        if (receiver is null)
        {
            return false;
        }

        var elementTags = GetReceiverElementTags(receiver, config);
        if (elementTags.State != IdState.Present)
        {
            return false;
        }

        info = elementTags;
        return true;
    }

    // For element-returning LINQ (`.First()`, `.Single()`, `.ElementAt()` etc.) surface
    // the receiver's element tag as the invocation's result tag — so `customerIds.First()`
    // is treated as a single Customer id.
    // `var x = <expr>;` — trace <expr>'s IdInfo and use it for reads of `x`.
    // Only Present results propagate; Unknown/NotPresent fall through to the
    // existing local-handling so LocalBindings (foreach) stays authoritative.
    static bool TryResolveLocalInitializer(
        ILocalReferenceOperation localRef,
        Config config,
        out IdInfo info)
    {
        info = IdInfo.Unknown;

        var reference = localRef.Local.DeclaringSyntaxReferences.FirstOrDefault();
        if (reference is null)
        {
            return false;
        }

        if (reference.GetSyntax() is not VariableDeclaratorSyntax
            {
                Initializer.Value: { } initializerSyntax
            })
        {
            return false;
        }

        var semanticModel = localRef.SemanticModel;
        if (semanticModel is null)
        {
            return false;
        }

        using var guard = ResolutionGuard.Enter(localRef.Local);
        if (!guard.Entered)
        {
            return false;
        }

        var initializerOp = semanticModel.GetOperation(initializerSyntax);
        if (initializerOp is null)
        {
            return false;
        }

        // The initializer only describes the local for as long as nothing else writes
        // to it. `var id = order.CustomerId; id = product.Id;` must not keep reporting
        // the first assignment's tag for every later read. Asked only once the
        // initializer has a tag to pass on, since an untagged one is discarded anyway.
        var resolved = GetAccessInfo(initializerOp, config);
        if (resolved.State != IdState.Present ||
            IsReassigned(localRef, config))
        {
            return false;
        }

        info = resolved;
        return true;
    }

    // `Guid a = a;` and `Guid a = b; Guid b = a;` are compile errors, but an analyzer
    // runs on half-typed code, so the resolver has to terminate on them rather than
    // recurse until the stack runs out — which kills csc / VBCSCompiler outright.
    // Thread-static because analysis is concurrent and the guard is per resolution
    // stack, not per compilation.
    readonly struct ResolutionGuard : IDisposable
    {
        [ThreadStatic]
        static HashSet<ISymbol>? active;

        readonly ISymbol? symbol;

        ResolutionGuard(ISymbol? symbol)
        {
            this.symbol = symbol;
            Entered = symbol is not null;
        }

        public bool Entered { get; }

        public static ResolutionGuard Enter(ISymbol symbol)
        {
            var set = active ??= new(SymbolEqualityComparer.Default);
            return new(set.Add(symbol) ? symbol : null);
        }

        public void Dispose()
        {
            if (symbol is not null)
            {
                active!.Remove(symbol);
            }
        }
    }

    // True when anything other than the declarator's own initializer writes to the
    // local: an assignment (simple, compound, deconstruction), an increment, or a
    // `ref` / `out` argument.
    //
    // The member body is walked once for every local it writes, and the set is kept for
    // the compilation. Walking it once per local cost a scan of the whole body for each
    // local read, which made analysis quadratic in the length of a method.
    static bool IsReassigned(ILocalReferenceOperation localRef, Config config)
    {
        IOperation root = localRef;
        while (root.Parent is { } parent)
        {
            root = parent;
        }

        // Keyed by syntax: an operation reached through SemanticModel.GetOperation and one
        // the driver handed to an action can belong to different instances of the same tree.
        if (!config.WrittenLocals.TryGetValue(root.Syntax, out var written))
        {
            written = new(SymbolEqualityComparer.Default);
            CollectWrittenLocals(root, written);
            config.WrittenLocals.TryAdd(root.Syntax, written);
        }

        return written.Contains(localRef.Local);
    }

    static void CollectWrittenLocals(IOperation operation, HashSet<ILocalSymbol> written)
    {
        // IAssignmentOperation covers simple, compound and deconstruction assignment —
        // a deconstruction target is a tuple, so the whole target subtree is searched.
        var target = operation switch
        {
            IAssignmentOperation assignment => assignment.Target,
            IIncrementOrDecrementOperation increment => increment.Target,
            IArgumentOperation {Parameter.RefKind: RefKind.Ref or RefKind.Out} argument => argument.Value,
            _ => null
        };
        if (target is not null)
        {
            AddReferencedLocals(target, written);
        }

        foreach (var child in operation.ChildOperations)
        {
            CollectWrittenLocals(child, written);
        }
    }

    static void AddReferencedLocals(IOperation operation, HashSet<ILocalSymbol> written)
    {
        if (operation is ILocalReferenceOperation reference)
        {
            written.Add(reference.Local);
        }

        foreach (var child in operation.ChildOperations)
        {
            AddReferencedLocals(child, written);
        }
    }

    static bool TryResolveLinqElementReturn(
        IInvocationOperation invocation,
        Config config,
        out IdInfo info)
    {
        info = IdInfo.Unknown;

        var targetMethod = invocation.TargetMethod;
        var name = targetMethod.Name;
        var isAsync = false;

        if (targetMethod.IsLinqMethod() && LinqExtensions.IsElementReturningLinq(name))
        {
            // sync System.Linq variant
        }
        else if (name.Length > 5 &&
                 name.EndsWith("Async", StringComparison.Ordinal) &&
                 LinqExtensions.IsElementReturningLinq(name.Substring(0, name.Length - 5)))
        {
            // EF Core / IQueryable async extensions participate by shape:
            // element-returning name + "Async" returning Task<T> / ValueTask<T>
            // whose T matches the receiver's element type.
            isAsync = true;
        }
        else
        {
            return false;
        }

        var receiver = invocation.GetLinqReceiver();
        if (receiver is null)
        {
            return false;
        }

        var resultType = invocation.Type;
        if (isAsync)
        {
            if (resultType is INamedTypeSymbol
                {
                    IsGenericType: true,
                    TypeArguments.Length: 1,
                    Name: "Task" or "ValueTask"
                } task)
            {
                resultType = task.TypeArguments[0];
            }
            else
            {
                return false;
            }
        }

        var element = receiver.Type.TryGetEnumerableElementType();
        if (element is null ||
            !SymbolEqualityComparer.Default.Equals(element, resultType))
        {
            return false;
        }

        var tags = GetReceiverElementTags(receiver, config);
        if (tags.State != IdState.Present)
        {
            return false;
        }

        info = tags;
        return true;
    }

    // Walk element-preserving calls backwards until we hit an expression whose symbol
    // (property/field/parameter/return) carries explicit [Id] tags on a collection-typed
    // declaration. Convention tagging is not applied here — the receiver has to be
    // explicitly tagged for element flow, otherwise generic collections without [Id]
    // would spuriously propagate.
    //
    // Select/SelectMany get their own handling (GetSelectElementTags) because the result
    // element type can differ from the source — the selector decides the new tag.
    static IdInfo GetReceiverElementTags(IOperation receiver, Config config)
    {
        // Iterates element-preserving LINQ chains instead of recursing — long method
        // chains (common in query-heavy code) would otherwise grow the stack linearly
        // with chain length.
        while (true)
        {
            receiver = receiver.Unwrap();

            if (receiver is IInvocationOperation inv)
            {
                var targetMethod = inv.TargetMethod;

                // A method that says what it returns outranks any shape rule. Without
                // this, `[return: Id("Order")] IEnumerable<Guid> OrdersOf(this
                // IEnumerable<Guid> customerIds)` was read as element-preserving and its
                // results came back tagged "Customer".
                var declared = GetReturnInfo(targetMethod, config);
                if (declared.State == IdState.Present)
                {
                    return declared;
                }

                if (targetMethod.IsSelectCall())
                {
                    return GetSelectElementTags(inv, config);
                }

                if (targetMethod.IsElementPreserving())
                {
                    var next = inv.GetLinqReceiver();
                    if (next is null)
                    {
                        return IdInfo.Unknown;
                    }

                    receiver = next;
                    continue;
                }
            }

            var symbol = receiver.GetReferencedSymbol();
            if (symbol is null)
            {
                return IdInfo.Unknown;
            }

            var symbolType = symbol.GetDeclaredType();
            if (symbolType.TryGetEnumerableElementType() is null)
            {
                return IdInfo.Unknown;
            }

            return GetExplicitCollectionTags(symbol, config);
        }
    }

    // Resolve `[Id]` / `[UnionId]` attributes for a collection-typed symbol, walking
    // the override and interface-implementation chain so an interface-declared tag
    // flows through its implementations. Convention tagging (name-based) is
    // deliberately skipped — a collection-typed member whose name happens to match
    // the `Id` / `XxxId` convention would spuriously acquire a tag that no caller
    // can opt out of.
    static IdInfo GetExplicitCollectionTags(ISymbol symbol, Config config)
    {
        if (TryGetFromIndex(symbol, config, out var indexed))
        {
            if (indexed.IsDefaultOrEmpty)
            {
                return IdInfo.NotPresent;
            }

            return IdInfo.Present(indexed);
        }

        if (symbol is IMethodSymbol method)
        {
            return GetReturnInfo(method, config);
        }

        var direct = GetIdFromAttributes(symbol.GetAttributes());
        if (direct.State == IdState.Present)
        {
            return direct;
        }

        if (symbol is IPropertySymbol property)
        {
            var inherited = GetPropertyIdFromHierarchy(property);
            if (inherited.State == IdState.Present)
            {
                return inherited;
            }

            if (property.FindRecordPrimaryParameter() is { } recordParameter)
            {
                var fromParameter = GetIdFromAttributes(recordParameter.GetAttributes());
                if (fromParameter.State == IdState.Present)
                {
                    return fromParameter;
                }
            }
        }
        else if (symbol is IParameterSymbol parameter)
        {
            var inherited = GetParameterIdFromHierarchy(parameter);
            if (inherited.State == IdState.Present)
            {
                return inherited;
            }

            // A record primary-ctor parameter carries a `[property: Id]` written on the
            // property it synthesizes — the mirror of the property branch above.
            if (parameter.FindRecordPrimaryProperty() is { } recordProperty)
            {
                var fromProperty = GetIdFromAttributes(recordProperty.GetAttributes());
                if (fromProperty.State == IdState.Present)
                {
                    return fromProperty;
                }
            }
        }

        var implicitTags = symbol.GetImplicitTagsFromContainingGenerics();
        if (!implicitTags.IsDefaultOrEmpty)
        {
            return IdInfo.PresentExplicit(implicitTags);
        }

        return IdInfo.NotPresent;
    }

    // Select/SelectMany can preserve, transform, or drop the tag depending on the
    // selector. Three shapes are recognised, all statically inspectable:
    //   1. Identity lambda `x => x` — result element tag = receiver element tag.
    //   2. Method group `.Select(SomeMethod)` — result tag = method's [return: Id].
    //   3. Expression-bodied lambda whose body resolves to a known tag.
    // Other selector shapes (multi-statement lambdas, untagged expressions) drop the tag.
    static IdInfo GetSelectElementTags(IInvocationOperation invocation, Config config)
    {
        var selector = invocation.FindSelectorArgument();
        if (selector is null)
        {
            return IdInfo.Unknown;
        }

        selector = selector.Unwrap();

        // IEnumerable<T>.Select passes Func<T,R> — the lambda sits inside an
        // IDelegateCreationOperation. IQueryable<T>.Select passes an
        // Expression<Func<T,R>> — the lambda surfaces directly after unwrap.
        // Peel either wrapper so method-group and expression-tree selectors
        // flow through the same analysis.
        var target = selector switch
        {
            IDelegateCreationOperation creation => creation.Target.Unwrap(),
            IAnonymousFunctionOperation or IMethodReferenceOperation => selector,
            _ => null
        };

        if (target is IMethodReferenceOperation methodRef)
        {
            return GetReturnInfo(methodRef.Method, config);
        }

        if (target is IAnonymousFunctionOperation lambda)
        {
            var body = lambda.GetSingleReturnExpression();
            if (body is null)
            {
                return IdInfo.Unknown;
            }

            if (body.IsIdentityReference(lambda))
            {
                var next = invocation.GetLinqReceiver();
                if (next is null)
                {
                    return IdInfo.Unknown;
                }

                return GetReceiverElementTags(next, config);
            }

            // Two-argument SelectMany: the body IS the inner collection, so its tags are
            // the collection's element tags. Resolving it as a value instead handed a
            // collection-typed expression to GetAccessInfo, which suppresses collection
            // tags — so SelectMany never passed an element tag through at all.
            if (invocation.IsCollectionSelector())
            {
                return GetReceiverElementTags(body, config);
            }

            return GetAccessInfo(body, config);
        }

        return IdInfo.Unknown;
    }

    // Reading a member off an anonymous-type instance: recover the tag from the
    // expression that initialised that member in the `new { ... }` creation. Two shapes
    // reach the creation — a local bound directly to it (`var a = new { Id = x }; a.Id`)
    // or a value materialised from a Select projection
    // (`q.Select(_ => new { _.Id }).Single().Id`). From the creation the member's
    // initializer resolves like any other source, so the tag on `x` / `_.Id` flows
    // through unchanged. Returns false — caller falls back to the convention path — when
    // the instance can't be traced to a creation or the member's initializer is untagged.
    static bool TryResolveAnonymousMember(
        IPropertyReferenceOperation prop,
        Config config,
        out IdInfo info)
    {
        info = IdInfo.Unknown;

        if (prop.Property.ContainingType is not {IsAnonymousType: true} ||
            prop.Instance is null)
        {
            return false;
        }

        var creation = FindAnonymousCreation(prop.Instance, config);
        if (creation is null)
        {
            return false;
        }

        var initializer = FindAnonymousMemberInitializer(creation, prop.Property.Name);
        if (initializer is null)
        {
            return false;
        }

        var resolved = GetAccessInfo(initializer, config);
        if (resolved.State != IdState.Present)
        {
            return false;
        }

        info = resolved;
        return true;
    }

    // Resolve the anonymous-object creation behind an instance expression. The creation
    // may appear directly, behind a local's initializer, behind the collection a LINQ
    // lambda parameter iterates, or as the selector body of a Select that an
    // element-returning call drew a single element from. Other shapes (member chains,
    // non-lambda parameters, opaque calls) return null.
    static IAnonymousObjectCreationOperation? FindAnonymousCreation(IOperation instance, Config config)
    {
        instance = instance.Unwrap();
        return instance switch
        {
            IAnonymousObjectCreationOperation creation => creation,
            ILocalReferenceOperation local => FindAnonymousCreationFromLocal(local, config),
            IParameterReferenceOperation param => FindAnonymousCreationFromLambdaParameter(param, config),
            IInvocationOperation invocation => FindAnonymousCreationFromChain(invocation),
            _ => null
        };
    }

    // `rows.Select(row => ... row.Member ...)` — the lambda parameter stands for one
    // element of the receiver, so the creation behind the receiver is the creation behind
    // the parameter. Following the receiver rather than stopping at the parameter is what
    // lets a projection be consumed by a Select/Where lambda instead of a foreach. The
    // recursion terminates because the receiver is a sibling of the lambda, never inside
    // it, so each hop moves strictly outward.
    static IAnonymousObjectCreationOperation? FindAnonymousCreationFromLambdaParameter(
        IParameterReferenceOperation param,
        Config config)
    {
        var receiver = param.GetLinqLambdaReceiver();
        if (receiver is null)
        {
            return null;
        }

        return FindAnonymousCreation(receiver, config);
    }

    // `var a = <expr>; a.Member` — trace the local to its declaration initializer and
    // resolve the creation from there. Mirrors TryResolveLocalInitializer's syntax walk.
    // A foreach loop variable (`foreach (var a in <collection>) { a.Member }`) traces
    // through the collection expression instead — the chain walk descends its
    // element-preserving / materializing calls to the projecting Select the same way.
    static IAnonymousObjectCreationOperation? FindAnonymousCreationFromLocal(
        ILocalReferenceOperation localRef,
        Config config)
    {
        var reference = localRef.Local.DeclaringSyntaxReferences.FirstOrDefault();
        if (reference is null)
        {
            return null;
        }

        var semanticModel = localRef.SemanticModel;
        if (semanticModel is null)
        {
            return null;
        }

        // Same cycle guard as TryResolveLocalInitializer: a local whose initializer
        // reaches itself would otherwise recurse forever.
        using var guard = ResolutionGuard.Enter(localRef.Local);
        if (!guard.Entered)
        {
            return null;
        }

        var sourceSyntax = reference.GetSyntax() switch
        {
            VariableDeclaratorSyntax {Initializer.Value: { } initializer} => initializer,
            ForEachStatementSyntax forEach => forEach.Expression,
            _ => null
        };
        if (sourceSyntax is null)
        {
            return null;
        }

        var sourceOp = semanticModel.GetOperation(sourceSyntax);
        if (sourceOp is null)
        {
            return null;
        }

        return FindAnonymousCreation(sourceOp, config);
    }

    // Walk a LINQ chain backwards to the Select whose selector builds the anonymous type.
    // Element-returning calls (Single/First/... and their `...Async` counterparts) and
    // element-preserving calls (Where/OrderBy/...) keep the projected element type, so
    // descend through them to their receiver; the Select yields the creation from its
    // selector body.
    static IAnonymousObjectCreationOperation? FindAnonymousCreationFromChain(
        IInvocationOperation invocation)
    {
        IOperation current = invocation;
        while (true)
        {
            current = current.Unwrap();
            if (current is not IInvocationOperation inv)
            {
                return null;
            }

            var method = inv.TargetMethod;
            if (method.IsSelectCall())
            {
                return GetSelectorAnonymousCreation(inv);
            }

            if (!method.IsElementReturningInvocation() &&
                !method.IsElementPreserving())
            {
                return null;
            }

            var next = inv.GetLinqReceiver();
            if (next is null)
            {
                return null;
            }

            current = next;
        }
    }

    // The anonymous creation a Select selector returns, when the selector is a single
    // lambda whose body is a `new { ... }`. Method-group and non-anon selectors yield null.
    static IAnonymousObjectCreationOperation? GetSelectorAnonymousCreation(IInvocationOperation selectInvocation)
    {
        var selector = selectInvocation.FindSelectorArgument();
        if (selector is null)
        {
            return null;
        }

        selector = selector.Unwrap();
        var target = selector switch
        {
            IDelegateCreationOperation creation => creation.Target.Unwrap(),
            IAnonymousFunctionOperation => selector,
            _ => null
        };

        if (target is not IAnonymousFunctionOperation lambda)
        {
            return null;
        }

        return lambda.GetSingleReturnExpression() as IAnonymousObjectCreationOperation;
    }

    // The initializer expression for `memberName` in an anonymous creation. Both shorthand
    // (`new { _.Id }`) and explicit (`new { Id = _.Id }`) members surface as a simple
    // assignment whose target is the anon property and whose value is the source.
    static IOperation? FindAnonymousMemberInitializer(
        IAnonymousObjectCreationOperation creation,
        string memberName)
    {
        foreach (var initializer in creation.Initializers)
        {
            if (initializer.Unwrap() is ISimpleAssignmentOperation
                {
                    Target: IPropertyReferenceOperation target,
                    Value: { } value
                } &&
                string.Equals(target.Property.Name, memberName, StringComparison.Ordinal))
            {
                return value.Unwrap();
            }
        }

        return null;
    }

    // GetReturnInfo, GetMemberAccessInfo and GetIdWithInheritance depend only on their
    // arguments and the Config, and every call site resolves the same few symbols over and
    // over — `list.Add`, `customer.Id`, an ILogger method. Each one walks the override
    // chain and every interface of the containing type, so the answers are kept for the
    // compilation. A race computes one twice and keeps the first; both are the same.
    static IdInfo GetReturnInfo(IMethodSymbol method, Config config)
    {
        if (config.ReturnInfos.TryGetValue(method, out var cached))
        {
            return cached;
        }

        var info = ComputeReturnInfo(method, config);
        config.ReturnInfos.TryAdd(method, info);
        return info;
    }

    static IdInfo GetMemberAccessInfo(ISymbol member, ITypeSymbol? receiverType, Config config)
    {
        var key = (member, receiverType);
        if (config.MemberAccessInfos.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var info = ComputeMemberAccessInfo(member, receiverType, config);
        config.MemberAccessInfos.TryAdd(key, info);
        return info;
    }

    static IdInfo GetIdWithInheritance(ISymbol symbol, Config config)
    {
        if (config.SymbolInfos.TryGetValue(symbol, out var cached))
        {
            return cached;
        }

        var info = ComputeIdWithInheritance(symbol, config);
        config.SymbolInfos.TryAdd(symbol, info);
        return info;
    }

    // Resolve tags on a method's return value. `[return: Id("Order")]` / `[return: UnionId(...)]`
    // on the method itself, or on any method it overrides / interface member it implements.
    // No naming convention — method names aren't a reliable tag source. Absence of an
    // attribute produces Unknown (not NotPresent) so untagged invocations like
    // `Guid.NewGuid()` stay silent — same policy as local variables and literals.
    static IdInfo ComputeReturnInfo(IMethodSymbol method, Config config)
    {
        if (TryGetFromIndex(method, config, out var indexed))
        {
            if (indexed.IsDefaultOrEmpty)
            {
                return IdInfo.Unknown;
            }

            return IdInfo.Present(indexed);
        }

        var direct = GetIdFromAttributes(method.GetReturnTypeAttributes());
        if (direct.State == IdState.Present)
        {
            return direct;
        }

        var overridden = method.OverriddenMethod;
        while (overridden is not null)
        {
            var info = GetIdFromAttributes(overridden.GetReturnTypeAttributes());
            if (info.State == IdState.Present)
            {
                return info;
            }

            overridden = overridden.OverriddenMethod;
        }

        foreach (var ifaceMember in method.ExplicitInterfaceImplementations)
        {
            var info = GetIdFromAttributes(ifaceMember.GetReturnTypeAttributes());
            if (info.State == IdState.Present)
            {
                return info;
            }
        }

        var containingType = method.ContainingType;
        if (containingType is not null)
        {
            foreach (var iface in containingType.AllInterfaces)
            {
                foreach (var ifaceMember in iface.GetMembers(method.Name).OfType<IMethodSymbol>())
                {
                    // FindImplementationForInterfaceMember answers with the definition
                    // (`Get<T>`), while a call site hands us the constructed `Get<int>`.
                    // Compare against ConstructedFrom so a generic method keeps the tags
                    // its interface declared; for a non-generic one it is the same symbol.
                    var impl = containingType.FindImplementationForInterfaceMember(ifaceMember);
                    if (!SymbolEqualityComparer.Default.Equals(impl, method.ConstructedFrom))
                    {
                        continue;
                    }

                    var info = GetIdFromAttributes(ifaceMember.GetReturnTypeAttributes());
                    if (info.State == IdState.Present)
                    {
                        return info;
                    }
                }
            }
        }

        return IdInfo.Unknown;
    }

    static void Cover(HashSet<ISymbol> coveredTypes, INamedTypeSymbol? type)
    {
        if (type is not null)
        {
            coveredTypes.Add(type);
        }
    }

    static IdInfo ComputeMemberAccessInfo(ISymbol member, ITypeSymbol? receiverType, Config config)
    {
        // An [assembly: ExternalId] mapping is the consumer overriding what it cannot
        // edit, so it beats the library's own index, attributes and conventions alike.
        if (config.ExternalIds.TryGetSymbolTags(member, receiverType, out var external))
        {
            return IdInfo.PresentExplicit(external);
        }

        var receiverTags = ImmutableArray.CreateBuilder<string>();
        var memberTags = ImmutableArray.CreateBuilder<string>();
        var explicitTags = ImmutableArray.CreateBuilder<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var explicitSeen = new HashSet<string>(StringComparer.Ordinal);
        var coveredTypes = new HashSet<ISymbol>(SymbolEqualityComparer.Default);

        // Pre-resolved index covers the library-side (member + its declaring-type receiver)
        // tag set directly. When hit, skip EnumerateMemberChain (AllInterfaces walk) — the
        // producer has already folded those contributions in for the concrete types it
        // owns. The receiver-type walk still runs, because a subclass declared in the
        // consuming project is something the producer could not have indexed: without it
        // `invoice.Id` on `Invoice : Entity` reads as "Entity" alone and every assignment
        // into an `[Id("Invoice")]` target is a false SIA001.
        var indexedAssembly = TryGetFromIndex(member, config, out var indexed)
            ? member.ContainingAssembly
            : null;
        if (indexedAssembly is not null)
        {
            foreach (var tag in indexed)
            {
                if (seen.Add(tag))
                {
                    memberTags.Add(tag);
                }
            }

            // An index that lists a wrapper-owned member as untagged must not silence the
            // wrapper rule — the producer had no way to express a type-derived tag.
            if (memberTags.Count == 0 &&
                config.Wrappers.TryGetSymbolTag(member, receiverType, out var indexedWrapperTag) &&
                seen.Add(indexedWrapperTag))
            {
                memberTags.Add(indexedWrapperTag);
            }
        }

        // 1. Walk the property's override + interface chain. At every level contribute
        //    the level's explicit [Id] tag, or — if the level has none — the convention
        //    tag for that level (type name for `Id`, prefix for `XxxId`). Explicit and
        //    convention tags merge into one set; users who want to broaden a convention
        //    tag stack explicit [Id]s on base / override members.
        var chain = indexedAssembly is null
            ? member.EnumerateMemberChain()
            : Enumerable.Empty<ISymbol>();
        foreach (var level in chain)
        {
            // A level only covers its containing type once it has actually contributed a
            // tag. Marking it up front silences the receiver-type walk for a level that
            // went on to contribute nothing — which is every metadata level, so
            // `product.Id` on a `Shop.Product` in a referenced project came back untagged
            // while the same shape with `Product : Entity` worked.
            var levelType = level.ContainingType?.OriginalDefinition;

            var explicitInfo = GetIdFromAttributes(level.GetAttributes());
            if (explicitInfo.State == IdState.Present)
            {
                Cover(coveredTypes, levelType);
                foreach (var tag in explicitInfo.Tags)
                {
                    if (seen.Add(tag))
                    {
                        memberTags.Add(tag);
                    }

                    if (explicitSeen.Add(tag))
                    {
                        explicitTags.Add(tag);
                    }
                }

                continue;
            }

            // Record primary-ctor parameters carry their [Id] / [UnionId] on the
            // parameter itself, not the synthesized property. Treat those tags as if
            // they lived on the property so receiver-chain walking sees them.
            if (level is IPropertySymbol recordProperty &&
                recordProperty.FindRecordPrimaryParameter() is { } recordParameter)
            {
                var parameterInfo = GetIdFromAttributes(recordParameter.GetAttributes());
                if (parameterInfo.State == IdState.Present)
                {
                    Cover(coveredTypes, levelType);
                    foreach (var tag in parameterInfo.Tags)
                    {
                        if (seen.Add(tag))
                        {
                            memberTags.Add(tag);
                        }

                        if (explicitSeen.Add(tag))
                        {
                            explicitTags.Add(tag);
                        }
                    }

                    continue;
                }
            }

            // Opt-in wrapper types: a level typed as a wrapper, or a wrapper's value
            // member, carries the wrapper's tag — for metadata levels too, since the tag
            // comes from the type rather than from anything the user could annotate.
            if (config.Wrappers.TryGetSymbolTag(level, receiverType, out var wrapperTag))
            {
                Cover(coveredTypes, levelType);
                if (seen.Add(wrapperTag))
                {
                    memberTags.Add(wrapperTag);
                }

                continue;
            }

            // Convention only applies to user-declared members. Library-declared levels
            // in the chain (e.g. an interface member in a referenced assembly) are
            // silently skipped — the user can't attach a tag to them.
            if (level.DeclaringSyntaxReferences.IsEmpty)
            {
                continue;
            }

            if (level is IPropertySymbol {IsIndexer: true})
            {
                continue;
            }

            // Opt-in suffix inference runs before the whole-name rule. Applies to
            // properties and fields at access sites (parameters don't participate in
            // the member-chain walk); mirrors the corresponding hook in
            // GetIdWithInheritance for parameter references.
            if (config.InferSuffixTags &&
                level is IPropertySymbol or IFieldSymbol &&
                SuffixInference.TryMatch(level.ConventionName(), config.KnownTags.Value.All, out var suffixTag))
            {
                Cover(coveredTypes, levelType);
                if (seen.Add(suffixTag))
                {
                    memberTags.Add(suffixTag);
                }

                continue;
            }

            if (TryGetConventionName(level, out var convName))
            {
                Cover(coveredTypes, levelType);
                if (seen.Add(convName))
                {
                    memberTags.Add(convName);
                }
            }
        }

        // 2. Receiver-type walk adds `Id`-convention tags for types in the static-receiver
        //    chain that were NOT covered by the member-chain walk. This catches the case
        //    where a derived type inherits `Id` without redeclaring it — the receiver-type
        //    contributes its conventional tag so `child1.Id` still carries "Child1".
        //    Only the `Id` rule applies here; `XxxId` is name-based and already captured.
        //    Stop at System.Object so "Object" never leaks into the tag set — relevant
        //    when the declaring type is an interface and `.BaseType` walks past it.
        //    A wrapper-typed `Id` is fully described by its type; `admin.Id` of type
        //    UserId must not gain "Admin".
        //    Types in a suppressed namespace or assembly contribute nothing: they are
        //    not the user's domain, which is the same contract KnownTags and wrapper
        //    recognition apply. This is deliberately not a "declared in metadata" gate —
        //    a domain type in a referenced project of the same solution has no syntax
        //    here either, and `product.Id` must keep carrying "Product". Without the gate
        //    `graphUser.Id` reads as {"User","DirectoryObject"} from Microsoft.Graph and
        //    every assignment of it into a tagged field is a false SIA001 the user cannot
        //    fix. The walk continues past a suppressed type: the boundary and the
        //    remaining chain are unaffected, only the tag is withheld.
        if (member.ConventionName() == "Id" &&
            member.ContainingType is { } memberContaining &&
            receiverType is INamedTypeSymbol rt &&
            !config.Wrappers.TryGetSymbolTag(member, receiverType, out _))
        {
            var boundary = memberContaining.OriginalDefinition;
            var current = rt;
            // Defensive cap against runaway walks from ill-formed metadata.
            for (var safety = 32; current is not null && safety > 0; safety--)
            {
                if (current.SpecialType == SpecialType.System_Object)
                {
                    break;
                }

                // On an index hit the producer's own types are already accounted for;
                // only receiver types it could not have seen contribute here.
                var indexedHere = indexedAssembly is not null &&
                                  SymbolEqualityComparer.Default.Equals(current.ContainingAssembly, indexedAssembly);

                if (!indexedHere &&
                    !coveredTypes.Contains(current.OriginalDefinition) &&
                    current.Name.Length > 0 &&
                    !config.Suppression.IsSuppressed(current) &&
                    seen.Add(current.Name))
                {
                    receiverTags.Add(current.Name);
                }

                if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, boundary))
                {
                    break;
                }

                current = current.BaseType;
            }
        }

        // Emit receiver-type tags (most-derived → base) before member-chain tags so the
        // single-value accessor used by code fixes picks the receiver's static type. For
        // `treasuryBid.Id` inherited from `BaseEntity`, FirstValue is "TreasuryBid"
        // rather than "BaseEntity" — matches what the user reads locally at the call
        // site and produces the more useful "Rename to treasuryBidId" suggestion.
        if (receiverTags.Count == 0 && memberTags.Count == 0)
        {
            return IdInfo.NotPresent;
        }

        return IdInfo.Present([.. receiverTags, .. memberTags], explicitTags.ToImmutable());
    }

    // Reads the [Id] attribute off a symbol, walking override / interface-impl chains
    // for properties so a derived class inherits the base's tag without having to
    // repeat the attribute. `new`-hide is NOT walked — `new` declares a fresh property
    // and the user is explicitly saying "this is not the base's property".
    //
    // Resolution order:
    //   0. `[assembly: ExternalId]` mapping for the symbol's declaring-type chain — the
    //      consumer's word about a member it does not own, so it precedes everything.
    //   1. Explicit [Id] on the symbol itself.
    //   2. Inherited [Id] via override/interface impl chain (properties & parameters).
    //   3. Opt-in wrapper type: the symbol's declared type is a wrapper, it is a
    //      wrapper's value member, or it is a wrapper's constructor / factory parameter
    //      (metadata symbols included). Other parameters declared on a wrapper are
    //      Unknown so no fix site ever lands inside the wrapper.
    //   4. Naming convention (user-declared properties/fields/parameters only).
    //   5. NotPresent.
    static IdInfo ComputeIdWithInheritance(ISymbol symbol, Config config)
    {
        if (config.ExternalIds.TryGetSymbolTags(symbol, receiverType: null, out var external))
        {
            return IdInfo.PresentExplicit(external);
        }

        if (TryGetFromIndex(symbol, config, out var indexed))
        {
            if (!indexed.IsDefaultOrEmpty)
            {
                return IdInfo.Present(indexed);
            }

            if (config.Wrappers.TryGetSymbolTag(symbol, receiverType: null, out var indexedWrapperTag))
            {
                return IdInfo.Present(indexedWrapperTag);
            }

            return IdInfo.NotPresent;
        }

        var direct = GetIdFromAttributes(symbol.GetAttributes());
        if (direct.State == IdState.Present)
        {
            return direct;
        }

        if (symbol is IPropertySymbol property)
        {
            var inherited = GetPropertyIdFromHierarchy(property);
            if (inherited.State == IdState.Present)
            {
                return inherited;
            }

            if (property.FindRecordPrimaryParameter() is { } recordParameter)
            {
                var fromParameter = GetIdFromAttributes(recordParameter.GetAttributes());
                if (fromParameter.State == IdState.Present)
                {
                    return fromParameter;
                }
            }
        }
        else if (symbol is IParameterSymbol parameter)
        {
            var inherited = GetParameterIdFromHierarchy(parameter);
            if (inherited.State == IdState.Present)
            {
                return inherited;
            }

            // A record primary-ctor parameter carries a `[property: Id]` written on the
            // property it synthesizes — the mirror of the property branch above.
            if (parameter.FindRecordPrimaryProperty() is { } recordProperty)
            {
                var fromProperty = GetIdFromAttributes(recordProperty.GetAttributes());
                if (fromProperty.State == IdState.Present)
                {
                    return fromProperty;
                }
            }
        }

        if (config.Wrappers.TryGetSymbolTag(symbol, receiverType: null, out var wrapperTag))
        {
            return IdInfo.Present(wrapperTag);
        }

        if (config.Wrappers.IsWrapperOwned(symbol))
        {
            return IdInfo.Unknown;
        }

        // Convention applies only to user-declared symbols. Library members (e.g.
        // `Diagnostic.Id`, `DateTime.Now`) never receive automatic tags — otherwise any
        // property named `Id` in referenced assemblies would suddenly carry a tag the
        // user can't change.
        if (!symbol.DeclaringSyntaxReferences.IsEmpty)
        {
            // Opt-in suffix inference runs before the whole-name rule. For
            // `sourceProductId` / `SourceProductId` the whole-name rule would infer
            // "SourceProduct" (which matches nothing and is noisy); the suffix rule
            // instead prefers "Product" when that is a known tag. Applies to
            // properties, fields, and parameters — DTO/command types with
            // `Source*Id` / `Target*Id` properties want the same relief. On suffix miss
            // we fall through to the existing whole-name rule, so current behavior is
            // unchanged for names that don't match a known suffix.
            if (config.InferSuffixTags &&
                symbol is IPropertySymbol or IFieldSymbol or IParameterSymbol &&
                SuffixInference.TryMatch(symbol.ConventionName(), config.KnownTags.Value.All, out var suffixTag))
            {
                return IdInfo.Present(suffixTag);
            }

            if (TryGetConventionName(symbol, out var conventionName))
            {
                return IdInfo.Present(conventionName);
            }
        }

        return direct;
    }

    // Collects every tag observed in the source compilation — both convention-derived
    // (via `TryGetConventionName`) and explicit ([Id]/[UnionId]). Drives the parameter
    // suffix-inference gate: a suffix match is only accepted when the candidate word
    // already exists as a tag in the compilation, which keeps incidental names like
    // `hashedId` or `rawId` from being picked up.
    // KnownTags powers suffix inference's "is this candidate a real domain?" check.
    // Two contributions qualify a tag as a domain:
    //   (1) A type that has a conventional `Id` member — declared directly OR inherited
    //       from a base type. The walk uses `compilation.GlobalNamespace` (merged across
    //       source AND referenced metadata, minus suppressed namespaces), so a project
    //       referencing a domain assembly that defines `AccessGroup` / `Group` still
    //       sees them as known tags. Without this, a Seeding project's `accessGroupId`
    //       parameter would resolve to `"Group"` (an explicit-tag match in source) even
    //       though `"AccessGroup"` is the right whole-prefix tag, defined upstream.
    //   (2) An explicit `[Id]` / `[UnionId]` / `[return: Id]` in this compilation's
    //       source. Cross-assembly explicit attributes already flow through the normal
    //       analyzer paths; KnownTags only needs the source ones here.
    // The rule-2 `XxxId` convention on properties/fields/parameters is deliberately
    // NOT included: it would create circularity for longest-first inference, where a
    // member like `sourceProductId` would contribute "SourceProduct" to the set and
    // then immediately match itself, defeating the descent to "Product". Domain-ness
    // needs an independent signal — a type or an explicit attribute — not the same
    // member name we're trying to classify.
    //   (3) With wrapper types opted in, every recognised wrapper vouches for its tag —
    //       a half-migrated codebase's `Guid sourceUserId` should resolve to "User" while
    //       the `UserId` wrapper still exists. Counted as a type tag so SIA005's
    //       "without my own attribute" probe keeps it.
    internal static TagIndex CollectKnownTags(
        Compilation compilation,
        Suppression suppression,
        WrapperTypes wrappers,
        ExternalIds externalIds)
    {
        var typeTags = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
        var explicitCounts = new Dictionary<string, int>(StringComparer.Ordinal);

        // An external mapping is vouched for by something other than the declaration
        // SIA005 is probing, so it counts with the type tags and survives `Without`.
        foreach (var tag in externalIds.AllTags)
        {
            typeTags.Add(tag);
        }

        foreach (var type in EnumerateAccessibleTypes(compilation.GlobalNamespace, suppression))
        {
            if (type.Name.Length > 0 && type.HasIdMemberInChain())
            {
                typeTags.Add(type.Name);
            }

            if (wrappers.TryGet(type, out var wrapper))
            {
                typeTags.Add(wrapper.Tag);
            }
        }

        foreach (var type in TypeEnumeration.EnumerateAll(compilation.Assembly.GlobalNamespace))
        {
            foreach (var member in type.GetMembers())
            {
                CountExplicitTags(explicitCounts, GetIdFromAttributes(member.GetAttributes()));

                if (member is IMethodSymbol method)
                {
                    CountExplicitTags(
                        explicitCounts,
                        GetIdFromAttributes(method.GetReturnTypeAttributes()));

                    foreach (var parameter in method.Parameters)
                    {
                        CountExplicitTags(
                            explicitCounts,
                            GetIdFromAttributes(parameter.GetAttributes()));
                    }
                }
            }
        }

        var types = typeTags.ToImmutable();
        return new(types.Union(explicitCounts.Keys), types, explicitCounts);
    }

    // Counts declarations per tag rather than just collecting the tag: SIA005 needs to
    // tell "only this declaration says so" from "something else says so too".
    static void CountExplicitTags(Dictionary<string, int> counts, IdInfo info)
    {
        if (info.State != IdState.Present)
        {
            return;
        }

        foreach (var tag in info.Tags)
        {
            counts.TryGetValue(tag, out var count);
            counts[tag] = count + 1;
        }
    }

    // Walks the merged global namespace (source + references) yielding types whose
    // containing namespace doesn't match any suppression pattern. The default suppression
    // set (`System*,Microsoft*`) keeps BCL types out of the walk — without it KnownTags
    // would balloon and traverse thousands of unrelated framework types per compilation.
    static IEnumerable<INamedTypeSymbol> EnumerateAccessibleTypes(
        INamespaceSymbol ns,
        Suppression suppression)
    {
        foreach (var member in ns.GetMembers())
        {
            switch (member)
            {
                case INamedTypeSymbol type:
                    if (suppression.IsSuppressed(type))
                    {
                        break;
                    }

                    yield return type;
                    foreach (var nested in TypeEnumeration.EnumerateNested(type))
                    {
                        yield return nested;
                    }

                    break;
                case INamespaceSymbol child:
                    // A namespace suppressed throughout holds nothing to yield, and with
                    // the default patterns that is most of the framework: skip it unopened.
                    if (suppression.SuppressesAllUnder(child))
                    {
                        break;
                    }

                    foreach (var t in EnumerateAccessibleTypes(child, suppression))
                    {
                        yield return t;
                    }

                    break;
            }
        }
    }

    static IdInfo GetParameterIdFromHierarchy(IParameterSymbol parameter)
    {
        if (parameter.ContainingSymbol is not IMethodSymbol method)
        {
            return IdInfo.NotPresent;
        }

        var ordinal = parameter.Ordinal;

        var overridden = method.OverriddenMethod;
        while (overridden is not null)
        {
            if (ordinal < overridden.Parameters.Length)
            {
                var info = GetIdFromAttributes(
                    overridden.Parameters[ordinal].GetAttributes());
                if (info.State == IdState.Present)
                {
                    return info;
                }
            }

            overridden = overridden.OverriddenMethod;
        }

        foreach (var ifaceMember in method.ExplicitInterfaceImplementations)
        {
            if (ordinal >= ifaceMember.Parameters.Length)
            {
                continue;
            }

            var info = GetIdFromAttributes(
                ifaceMember.Parameters[ordinal].GetAttributes());
            if (info.State == IdState.Present)
            {
                return info;
            }
        }

        var containingType = method.ContainingType;
        if (containingType is null)
        {
            return IdInfo.NotPresent;
        }

        foreach (var iface in containingType.AllInterfaces)
        {
            foreach (var ifaceMember in iface.GetMembers(method.Name).OfType<IMethodSymbol>())
            {
                // ConstructedFrom, not the symbol itself: a call to `Put<int>` carries
                // the constructed method, while the implementation lookup returns the
                // definition `Put<T>` the interface was matched against.
                var impl = containingType.FindImplementationForInterfaceMember(ifaceMember);
                if (!SymbolEqualityComparer.Default.Equals(impl, method.ConstructedFrom))
                {
                    continue;
                }

                if (ordinal >= ifaceMember.Parameters.Length)
                {
                    continue;
                }

                var info = GetIdFromAttributes(
                    ifaceMember.Parameters[ordinal].GetAttributes());
                if (info.State == IdState.Present)
                {
                    return info;
                }
            }
        }

        return IdInfo.NotPresent;
    }

    static IdInfo GetPropertyIdFromHierarchy(IPropertySymbol property)
    {
        // Walk the `override` chain bottom-up. First [Id] found wins.
        var overridden = property.OverriddenProperty;
        while (overridden is not null)
        {
            var info = GetIdFromAttributes(overridden.GetAttributes());
            if (info.State == IdState.Present)
            {
                return info;
            }

            overridden = overridden.OverriddenProperty;
        }

        // Explicit interface implementations carry their target interface member directly.
        foreach (var ifaceMember in property.ExplicitInterfaceImplementations)
        {
            var info = GetIdFromAttributes(ifaceMember.GetAttributes());
            if (info.State == IdState.Present)
            {
                return info;
            }
        }

        // Implicit interface impls: walk the containing type's interfaces and ask each
        // whether this property satisfies one of its members.
        var containingType = property.ContainingType;
        if (containingType is null)
        {
            return IdInfo.NotPresent;
        }

        foreach (var iface in containingType.AllInterfaces)
        {
            foreach (var ifaceMember in iface.GetMembers(property.Name).OfType<IPropertySymbol>())
            {
                var impl = containingType.FindImplementationForInterfaceMember(ifaceMember);
                if (!SymbolEqualityComparer.Default.Equals(impl, property))
                {
                    continue;
                }

                var info = GetIdFromAttributes(ifaceMember.GetAttributes());
                if (info.State == IdState.Present)
                {
                    return info;
                }
            }
        }

        return IdInfo.NotPresent;
    }

    // Peel off conversions and `await` so the resolver sees the value-producing operation
    // underneath. An `await task` result carries the tag of the method that produced the
    // task, so unwrapping lets `[return: Id]` on an async method flow through the await.
    static IdInfo GetIdFromAttributes(ImmutableArray<AttributeData> attributes)
    {
        // Id and UnionId on the same declaration are rare but legal (different attribute
        // classes). If they coexist the tags union, which is consistent with the rest of
        // the analyzer treating Id-family attrs as a single set.
        //
        // Most declarations carry no Id-family attribute, so nothing is allocated until
        // one turns up.
        ImmutableArray<string>.Builder? tags = null;

        foreach (var attribute in attributes)
        {
            if (attribute.IsNamed(IdAttributeExtensions.IdMetadataName))
            {
                if (attribute.ConstructorArguments.Length > 0 &&
                    attribute.ConstructorArguments[0].Value is string {Length: > 0} s)
                {
                    AddTag(ref tags, s);
                }

                continue;
            }

            if (attribute.TryGetGenericIdTag(out var genericTag))
            {
                AddTag(ref tags, genericTag);
                continue;
            }

            if (attribute.IsNamed(IdAttributeExtensions.UnionIdMetadataName))
            {
                foreach (var option in attribute.ExtractUnionOptions())
                {
                    AddTag(ref tags, option);
                }

                continue;
            }

            if (attribute.TryGetGenericUnionIdTags(out var genericUnionTags))
            {
                foreach (var option in genericUnionTags)
                {
                    AddTag(ref tags, option);
                }
            }
        }

        if (tags is null)
        {
            return IdInfo.NotPresent;
        }

        return IdInfo.PresentExplicit(tags.ToImmutable());
    }

    // A declaration's tags number a handful at most, so a linear check stands in for a set.
    static void AddTag(ref ImmutableArray<string>.Builder? tags, string tag)
    {
        tags ??= ImmutableArray.CreateBuilder<string>();
        if (!tags.Contains(tag))
        {
            tags.Add(tag);
        }
    }

    // A wrapper-typed member, a wrapper's value member or a wrapper's constructor /
    // factory parameter carries a type-derived tag: adding or renaming there cannot change
    // it, and the declaration may be the record header of the wrapper itself. Such a side
    // is not a fix site unless it also carries an explicit attribute the user could change.
    static ISymbol? FixSite(ISymbol? symbol, IdInfo info, Config config)
    {
        if (symbol is null ||
            HasNoEditableDeclaration(symbol))
        {
            return null;
        }

        if (info.ExplicitTags.IsDefaultOrEmpty &&
            config.Wrappers.TryGetSymbolTag(symbol, receiverType: null, out _))
        {
            return null;
        }

        return symbol;
    }

    // With suffix inference off, the names on either side of a SIA001 that the suffix
    // rule would re-read into a different tag — returned only when those re-read tags
    // clear the mismatch, so the message's hint is never a dead end. Both sides are
    // re-read together: `sourceProductId` into `targetProductId` needs both.
    // Only reported mismatches get here, so the lazy known-tag set is built for
    // compilations that already have one, never for clean ones.
    static ImmutableArray<(ISymbol Symbol, string Tag)> SuffixRetags(
        ISymbol? sourceSymbol,
        IdInfo source,
        ISymbol? targetSymbol,
        IdInfo target,
        bool symmetric,
        Config config)
    {
        if (config.InferSuffixTags)
        {
            return [];
        }

        var sourceRetagged = TrySuffixRetag(sourceSymbol, source, config, out var sourceTag);
        var targetRetagged = TrySuffixRetag(targetSymbol, target, config, out var targetTag);
        if (!sourceRetagged && !targetRetagged)
        {
            return [];
        }

        var newSource = source;
        if (sourceRetagged)
        {
            newSource = IdInfo.Present(sourceTag);
        }

        var newTarget = target;
        if (targetRetagged)
        {
            newTarget = IdInfo.Present(targetTag);
        }

        if (!Accepts(newSource, newTarget, symmetric, config))
        {
            return [];
        }

        var retags = ImmutableArray.CreateBuilder<(ISymbol Symbol, string Tag)>();
        if (sourceRetagged)
        {
            retags.Add((sourceSymbol!, sourceTag));
        }

        if (targetRetagged)
        {
            retags.Add((targetSymbol!, targetTag));
        }

        return retags.ToImmutable();
    }

    // Same acceptance rule Report / AnalyzeBinaryOperator apply: a flow widens the source
    // only, equality widens both.
    static bool Accepts(IdInfo source, IdInfo target, bool symmetric, Config config)
    {
        if (target.IntersectsWith(source))
        {
            return true;
        }

        if (symmetric)
        {
            return Widen(target, config).IntersectsWith(Widen(source, config));
        }

        return target.IntersectsWith(Widen(source, config));
    }

    // A side qualifies only when its tag is exactly the whole-name convention tag — the
    // one step the suffix rule would have run ahead of. Anything explicit, inherited,
    // wrapper-derived or receiver-walked keeps its tag with the option on too.
    static bool TrySuffixRetag(ISymbol? symbol, IdInfo info, Config config, out string tag)
    {
        tag = "";
        if (symbol is not (IPropertySymbol or IFieldSymbol or IParameterSymbol) ||
            symbol.DeclaringSyntaxReferences.IsEmpty ||
            !info.ExplicitTags.IsDefaultOrEmpty ||
            info.Tags.Length != 1 ||
            !TryGetConventionName(symbol, out var conventionName) ||
            info.Tags[0] != conventionName ||
            !SuffixInference.TryMatch(symbol.ConventionName(), config.KnownTags.Value.All, out tag))
        {
            return false;
        }

        return tag != conventionName;
    }

    // Declarations no fix can be written against, so SIA002 / SIA003 stay silent and
    // SIA001 reports with an empty slot rather than pointing at them.
    //
    // A lambda parameter only accepts an attribute inside a parenthesized parameter list,
    // and even then not in an expression tree (CS8972). The bare form the fixer produces
    // — `ids.Any([Id<Order>] x => ...)` — binds the attribute to the lambda instead,
    // which is CS8916 plus CS0592. The annotation that helps is on the collection being
    // queried, and that one the user writes.
    //
    // A tuple element's declaration lives inside a tuple TYPE, so every fix climbs out of
    // it to the enclosing parameter: `[Id]` then describes the whole tuple and the
    // diagnostic survives, while a rename silently rewrites the element.
    static bool HasNoEditableDeclaration(ISymbol symbol) =>
        symbol is IParameterSymbol {ContainingSymbol: IMethodSymbol {MethodKind: MethodKind.LambdaMethod}} or
            IFieldSymbol {ContainingType.IsTupleType: true};

    static void Report(
        OperationAnalysisContext context,
        Location location,
        ISymbol? sourceSymbol,
        IdInfo source,
        ITypeSymbol? sourceType,
        ISymbol targetSymbol,
        IdInfo target,
        Config config)
    {
        if (source.State == IdState.Unknown ||
            IsInertTarget(targetSymbol, target, config))
        {
            return;
        }

        // A wrapper flowing as itself (into its own type, a base, an interface, object,
        // a substituted T) leaks no primitive — the compiler already type-checked it.
        var intact = config.Wrappers.TravelsIntact(sourceType, targetSymbol.GetDeclaredType(), config.Compilation);

        if (source.State == IdState.Present &&
            target.State == IdState.Present)
        {
            if (intact &&
                source.ExplicitTags.IsDefaultOrEmpty &&
                target.ExplicitTags.IsDefaultOrEmpty)
            {
                return;
            }

            // Source and target sets must overlap — at least one shared tag means the
            // value could legitimately flow in. Intersection is symmetric, so it handles
            // both receiver-walked covariant sources (`child.Id` = {"Child","Base"}) and
            // union-tagged targets (`[UnionId("A","B")]` accepts "A" or "B") uniformly.
            // The unwidened sets settle nearly every call, so they are compared first and
            // the ancestor walk only runs for the ones that would otherwise be reported.
            if (target.IntersectsWith(source))
            {
                return;
            }

            // Widen the source only: a derived-tagged value can flow where a base-tagged
            // target is expected, but not the other way around.
            var widenedSource = Widen(source, config);
            if (!target.IntersectsWith(widenedSource))
            {
                // Attach both declarations as additional locations so the code fix can
                // offer to fix either side. Slot 0 is always the target; slot 1 is the
                // source (when user-owned; library refs are reported as null sentinel).
                Rules.ReportMismatch(
                    context,
                    config.GenericTag,
                    location,
                    sourceSymbol,
                    FixSite(sourceSymbol, source, config),
                    source,
                    targetSymbol,
                    FixSite(targetSymbol, target, config),
                    target,
                    SuffixRetags(sourceSymbol, source, targetSymbol, target, symmetric: false, config));
            }

            return;
        }

        if (source.State == IdState.NotPresent &&
            target.State == IdState.Present)
        {
            // Don't fire when the untagged source is in referenced metadata (e.g. Guid.Empty).
            // The fix adds [Id] to the source's declaration; if we can't modify it, the
            // diagnostic is just noise.
            if (sourceSymbol is null ||
                sourceSymbol.DeclaringSyntaxReferences.IsEmpty)
            {
                return;
            }

            if (HasNoEditableDeclaration(sourceSymbol))
            {
                return;
            }

            if (config.Suppression.IsSuppressed(sourceSymbol))
            {
                return;
            }

            // Param-name ↔ member-name correspondence: a parameter whose name maps
            // (first-char-upper) to the target's name is the obvious carrier for that
            // member's value. The user has already expressed the binding through naming
            // — requiring an extra `[Id("X")]` on the parameter would be noise. Covers
            // primary-ctor `Tenant(string id) { Id { get; } = id; }`, regular-ctor
            // `Tenant(string id) => Id = id;`, and trivial setters
            // `void Reset(string id) => Id = id;` uniformly.
            //
            // Backing fields count too, compared through ConventionName so the
            // underscore prefix is not part of what is matched: `_id = id` is the same
            // statement as `Id = id` and must read the same way.
            //
            // Tag mismatches via an explicit attribute on the parameter aren't silenced
            // here — those flow through the SIA001 branch above (source is Present),
            // not this one (source is NotPresent).
            if (sourceSymbol is IParameterSymbol parameter &&
                TargetConventionName(targetSymbol) is { } targetName &&
                ParameterNameCorrespondsToProperty(parameter.Name, targetName))
            {
                return;
            }

            // Fix site is the source symbol's declaration (add Id matching target). The
            // codefix splits the pipe-delimited tags and offers one fix per option plus a
            // combined [UnionId(...)] when the target is multi-tag.
            Rules.ReportMissingSource(context, config.GenericTag, location, sourceSymbol, targetSymbol, target);
            return;
        }

        if (source.State == IdState.Present &&
            target.State == IdState.NotPresent)
        {
            if (intact)
            {
                return;
            }

            // Fix site is the target symbol's declaration (add Id matching source).
            // IsInertTarget has already turned away the targets that cannot take one.
            Rules.ReportDropped(context, config.GenericTag, location, sourceSymbol, source, targetSymbol);
        }
    }

    // True when no flow into this target can be reported, whatever the source turns out
    // to be. Report starts with it, and the flow actions ask it before resolving the
    // source, so the receiver walk, a local's initializer or a call's declared return are
    // only resolved when a diagnostic could come of them. An untagged target can only take
    // SIA003, and most arguments go to BCL parameters, which cannot.
    static bool IsInertTarget(ISymbol targetSymbol, IdInfo target, Config config)
    {
        // Anonymous-type properties can't carry [Id], so any diagnostic against one as a
        // target has no fix site (covers SIA001/SIA002/SIA003 from a `new { X = expr }`
        // initializer's synthesized assignment, and any other write where the target lives
        // on an anonymous type). Reads from anon properties still carry their convention
        // tag — see TryGetConventionName.
        if (targetSymbol is IPropertySymbol {ContainingType.IsAnonymousType: true} ||
            target.State == IdState.Unknown)
        {
            return true;
        }

        if (target.State != IdState.NotPresent)
        {
            return false;
        }

        // The rest only gate SIA003, the one rule an untagged target can raise.
        //
        // Don't fire when the target is declared in referenced metadata (BCL, third-party
        // libraries). Library authors can't apply [Id], and boundary APIs like
        // Equals(Guid), CompareTo, Dictionary<Guid,T>.this[Guid] would otherwise produce
        // constant noise when passing any tagged value to them.
        //
        // Nor when the target's declared type can't meaningfully carry a tag — `object`
        // parameters/props (logging, serialization) and any shape still holding an open
        // type parameter (`T`, `List<T>`, `TestEntity<T>`, `T[]`). Adding [Id] to these
        // wouldn't express intent, and the common case (passing a tagged id into an
        // ILogger-like helper or a generic wrapper) would otherwise produce constant noise.
        return targetSymbol.DeclaringSyntaxReferences.IsEmpty ||
               HasNoEditableDeclaration(targetSymbol) ||
               config.Suppression.IsSuppressed(targetSymbol) ||
               IsBoundaryTarget(targetSymbol);
    }

    static string? TargetConventionName(ISymbol target) =>
        target switch
        {
            IPropertySymbol property => property.Name,
            IFieldSymbol field => field.ConventionName(),
            _ => null
        };

    // Parameters are camelCase, properties PascalCase — so `id` ↔ `Id` and
    // `customerId` ↔ `CustomerId` should match. Compare ordinal after upper-casing
    // the parameter's first character, matching the same casing rule already used
    // by convention rule 2.
    static bool ParameterNameCorrespondsToProperty(string parameterName, string propertyName)
    {
        if (parameterName.Length == 0 || parameterName.Length != propertyName.Length)
        {
            return false;
        }

        if (char.ToUpperInvariant(parameterName[0]) != propertyName[0])
        {
            return false;
        }

        for (var i = 1; i < parameterName.Length; i++)
        {
            if (parameterName[i] != propertyName[i])
            {
                return false;
            }
        }

        return true;
    }

    static bool IsBoundaryTarget(ISymbol target)
    {
        // Anonymous-type members are filtered out earlier in Report, so they can't reach
        // here. The remaining checks cover targets whose declared type can't meaningfully
        // hold a tag.
        //
        // Every one of these is already substituted at the access site: a parameter of a
        // generic method (T → Guid), and equally a property or field reached through a
        // constructed receiver (`Box<Guid>.Content`). Inspect the original definition so
        // the type-parameter check sees the `T` the declaration actually wrote — the
        // declaration is the fix site, and `[Id]` on `Box<T>.Content` would bind every
        // other closing of T too.
        var type = target switch
        {
            IParameterSymbol parameter => parameter.OriginalDefinition.Type,
            IPropertySymbol property => property.OriginalDefinition.Type,
            IFieldSymbol field => field.OriginalDefinition.Type,
            _ => null
        };

        if (type is null)
        {
            return false;
        }

        // A bare `T`, plus any constructed type that still has an open type parameter
        // anywhere in its type arguments (`TestEntity<T>`, `List<T>`, `Dictionary<Guid,T>`).
        // The target can't meaningfully carry a domain tag while T is unbound — the user
        // would have to know in advance every closing T at every call site, which defeats
        // the purpose of writing a generic helper. `object` is suppressed for the same
        // reason: it erases identity at the boundary.
        return type.SpecialType == SpecialType.System_Object ||
               type.ContainsOpenTypeParameter();
    }
}
