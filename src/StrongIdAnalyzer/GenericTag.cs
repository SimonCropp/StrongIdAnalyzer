// Whether `[Id<tag>]` would compile on `site`'s declaration: the generic attribute is only
// emitted from C# 11, and the name has to bind to exactly one non-generic, non-static
// type there (CS0104 / CS0305 / CS0718 otherwise). Shared by SIA009 and the Fix clauses
// of SIA001–SIA003 and SIA006, and mirrored by the fixer's ShouldUseGenericAsync.
//
// One per compilation, shared by every Config: the answer depends on no option. The
// lookup lists every member of each namespace a `using` imports and filters them by name,
// so under `using System;` it reads the whole System namespace of every reference: about
// 2 ms the first time in a compilation, about 9 µs a call after that. A message renders
// each tag at least twice, and a mismatch repeated through a method renders the same tags
// at the same scope every time, so answers are kept per tag and scope.

sealed class GenericTag(Compilation compilation)
{
    ConcurrentDictionary<(SyntaxNode Scope, string Tag), bool> answers = new();

    public bool Compiles(ISymbol? site, string tag)
    {
        if (site is null ||
            site.DeclaringSyntaxReferences.IsEmpty)
        {
            return false;
        }

        var reference = site.DeclaringSyntaxReferences[0];
        var tree = reference.SyntaxTree;
        if (!compilation.ContainsSyntaxTree(tree))
        {
            return false;
        }

        return Compiles(tree, reference.Span.Start, tag, null);
    }

    // At a location rather than a declaration: the diagnostic's own position, used when
    // rendering what a side currently carries.
    public bool Compiles(Location location, string tag)
    {
        var tree = location.SourceTree;
        if (tree is null ||
            !compilation.ContainsSyntaxTree(tree))
        {
            return false;
        }

        return Compiles(tree, location.SourceSpan.Start, tag, null);
    }

    public bool Compiles(SemanticModel model, int position, string tag) =>
        Compiles(model.SyntaxTree, position, tag, model);

    bool Compiles(SyntaxTree tree, int position, string tag, SemanticModel? model)
    {
        if (tree.Options is not CSharpParseOptions {LanguageVersion: >= LanguageVersion.CSharp11} ||
            !SyntaxFacts.IsValidIdentifier(tag))
        {
            return false;
        }

        var key = (Scope(tree, position), tag);
        if (answers.TryGetValue(key, out var compiles))
        {
            return compiles;
        }

        compiles = Resolve(model ?? compilation.GetSemanticModel(tree), position, tag);
        answers.TryAdd(key, compiles);
        return compiles;
    }

    static bool Resolve(SemanticModel model, int position, string tag)
    {
        INamedTypeSymbol? only = null;
        foreach (var symbol in model.LookupNamespacesAndTypes(position, name: tag))
        {
            if (symbol is not INamedTypeSymbol named)
            {
                continue;
            }

            if (only is not null)
            {
                return false;
            }

            only = named;
        }

        return only is {Arity: 0, IsStatic: false, TypeKind: not TypeKind.Error};
    }

    // Two positions with the same key see the same types by name. The key is the innermost
    // declaration that can bring a type name into scope: a namespace, a type, a member (a
    // generic method brings its type parameters) or a local function. When the position is
    // inside one of that declaration's parts, the key is the part instead, since a type's
    // attribute lists, base list and members, or a method's attributes, parameters and
    // body, need not see the same names. Inside a part, only another such declaration adds
    // a type name, and it would then be the innermost.
    static SyntaxNode Scope(SyntaxTree tree, int position)
    {
        var root = tree.GetRoot();
        SyntaxNode? part = null;
        for (var node = root.FindToken(position).Parent; node is not null; node = node.Parent)
        {
            if (node is MemberDeclarationSyntax or LocalFunctionStatementSyntax or CompilationUnitSyntax)
            {
                return part ?? node;
            }

            part = node;
        }

        return root;
    }
}
