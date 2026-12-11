public class IdAttributeGeneratorTests
{
    [Test]
    public async Task EmitsIdAttribute()
    {
        var runResult = RunGenerator("public class Dummy {}");

        await Assert.That(runResult.Diagnostics.Length).IsEqualTo(0);

        var generated = runResult.GeneratedTrees
            .Single(_ => _.FilePath.EndsWith("IdAttribute.g.cs"));
        var text = generated.ToString();

        await Assert.That(text.Contains("sealed class IdAttribute")).IsTrue();
        await Assert.That(text.Contains("sealed class ExternalIdAttribute")).IsTrue();
        await Assert.That(text.Contains("namespace StrongIdAnalyzer")).IsTrue();
    }

    [Test]
    public async Task ConsumerCodeUsingExternalIdAttribute_Compiles()
    {
        var source =
            """
            using System.Diagnostics;

            [assembly: ExternalId(typeof(Process), nameof(Process.Id), "Process")]
            [assembly: ExternalId(typeof(Process), nameof(Process.SessionId), "Session", "LogonSession")]

            public class Holder
            {
                public int ProcessId { get; set; }

                public void Use(Process process) => ProcessId = process.Id;
            }
            """;

        var compilation = BuildCompilation(source);
        var driver = CSharpGeneratorDriver.Create(new IdAttributeGenerator());
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var updated, out var genDiagnostics);

        await Assert.That(genDiagnostics.Length).IsEqualTo(0);

        var errors = updated.GetDiagnostics()
            .Where(_ => _.Severity == DiagnosticSeverity.Error)
            .ToArray();
        await Assert.That(errors.Length).IsEqualTo(0);
    }

    [Test]
    public async Task ConsumerCodeUsingIdAttribute_Compiles()
    {
        var source =
            """
            using System;

            public class Target
            {
                public static void Consume([Id("Order")] Guid value) { }
            }

            public class Holder
            {
                [Id("Order")]
                public Guid Value { get; set; }

                public void Use() => Target.Consume(Value);
            }
            """;

        var compilation = BuildCompilation(source);
        var driver = CSharpGeneratorDriver.Create(new IdAttributeGenerator());
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var updated, out var genDiagnostics);

        await Assert.That(genDiagnostics.Length).IsEqualTo(0);

        var errors = updated.GetDiagnostics()
            .Where(_ => _.Severity == DiagnosticSeverity.Error)
            .ToArray();
        await Assert.That(errors.Length).IsEqualTo(0);
    }

    [Test]
    public async Task SkipsEmit_WhenAttributeVisibleFromReference()
    {
        // Simulate an upstream assembly that already has StrongIdAnalyzer.IdAttribute
        // exposed (public here stands in for InternalsVisibleTo).
        var upstreamSource =
            """
            namespace StrongIdAnalyzer;
            using System;
            public sealed class IdAttribute(string type) : Attribute;
            """;
        var upstream = CSharpCompilation.Create(
            "Upstream",
            [CSharpSyntaxTree.ParseText(upstreamSource)],
            TrustedReferences.All,
            new(OutputKind.DynamicallyLinkedLibrary));

        using var peStream = new MemoryStream();
        var emitResult = upstream.Emit(peStream);
        await Assert.That(emitResult.Success).IsTrue();
        peStream.Position = 0;
        var upstreamRef = MetadataReference.CreateFromStream(peStream);

        var compilation = CSharpCompilation.Create(
            "Downstream",
            [CSharpSyntaxTree.ParseText("public class Dummy {}")],
            [.. TrustedReferences.All, upstreamRef],
            new(OutputKind.DynamicallyLinkedLibrary));

        var driver = CSharpGeneratorDriver.Create(new IdAttributeGenerator());
        var runResult = driver.RunGenerators(compilation).GetRunResult();

        var generated = runResult.GeneratedTrees
            .Where(_ => _.FilePath.EndsWith("IdAttribute.g.cs"))
            .ToArray();
        await Assert.That(generated.Length).IsEqualTo(0);

        var globalUsings = runResult.GeneratedTrees
            .Single(_ => _.FilePath.EndsWith("IdAttributeGlobalUsings.g.cs"));
        await Assert.That(globalUsings.ToString().Contains("global using StrongIdAnalyzer"))
            .IsTrue();
    }

    // The generated source is parsed at the CONSUMER's language version. A netstandard2.0
    // or .NET Framework project defaults to C# 7.3, where a file-scoped namespace, a
    // `global using` and a primary constructor are all errors — so referencing the
    // analyzer at all stopped such a project from compiling. The declarations are written
    // in syntax every compiler accepts; only the generic attribute forms (C# 11) and the
    // `global using` (C# 10) are gated.
    [Test]
    [Arguments(LanguageVersion.CSharp7_3)]
    [Arguments(LanguageVersion.CSharp8)]
    [Arguments(LanguageVersion.CSharp9)]
    [Arguments(LanguageVersion.CSharp10)]
    [Arguments(LanguageVersion.CSharp11)]
    [Arguments(LanguageVersion.CSharp12)]
    public async Task GeneratedAttributes_CompileOnEveryLanguageVersion(LanguageVersion version)
    {
        var source = version >= LanguageVersion.CSharp10
            ? "public class Dummy { }"
            : """
              using StrongIdAnalyzer;

              public class Dummy { }
              """;

        var compilation = BuildCompilation(source, version);
        var parseOptions = new CSharpParseOptions(version);
        var driver = CSharpGeneratorDriver.Create(
            [new IdAttributeGenerator().AsSourceGenerator()],
            parseOptions: parseOptions);
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var updated, out var generatorDiagnostics);

        await Assert.That(generatorDiagnostics.Length).IsEqualTo(0);

        var errors = updated.GetDiagnostics()
            .Where(_ => _.Severity == DiagnosticSeverity.Error)
            .ToArray();
        await Assert.That(string.Join("\n", errors.Select(_ => _.ToString()))).IsEqualTo("");
    }

    // A consumer that sets GenerateDocumentationFile parses the generated source with doc
    // comments checked, so a broken one there is a warning in their build, and an error
    // under TreatWarningsAsErrors. ExternalIdAttribute's summary once named its constructor
    // parameters with paramref, which is CS1734 on a class. Dummy is internal so that it
    // does not raise CS1591 itself.
    [Test]
    [Arguments(LanguageVersion.CSharp7_3)]
    [Arguments(LanguageVersion.CSharp10)]
    [Arguments(LanguageVersion.CSharp11)]
    public async Task GeneratedDocComments_AreValid(LanguageVersion version)
    {
        var parseOptions = new CSharpParseOptions(version, DocumentationMode.Diagnose);
        var compilation = CSharpCompilation.Create(
            "Tests",
            [CSharpSyntaxTree.ParseText("class Dummy { }", parseOptions)],
            TrustedReferences.All,
            new(OutputKind.DynamicallyLinkedLibrary));
        var driver = CSharpGeneratorDriver.Create(
            [new IdAttributeGenerator().AsSourceGenerator()],
            parseOptions: parseOptions);
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var updated, out var generatorDiagnostics);

        await Assert.That(generatorDiagnostics.Length).IsEqualTo(0);

        var warnings = updated.GetDiagnostics()
            .Where(_ => _.Severity >= DiagnosticSeverity.Warning)
            .ToArray();
        await Assert.That(string.Join("\n", warnings.Select(_ => _.ToString()))).IsEqualTo("");
    }

    [Test]
    public async Task GlobalUsing_OnlyEmittedFromCSharp10()
    {
        var below = RunGenerator("public class Dummy { }", LanguageVersion.CSharp9);
        await Assert.That(below.GeneratedTrees.Any(_ => _.FilePath.EndsWith("IdAttributeGlobalUsings.g.cs")))
            .IsFalse();

        var above = RunGenerator("public class Dummy { }", LanguageVersion.CSharp10);
        await Assert.That(above.GeneratedTrees.Any(_ => _.FilePath.EndsWith("IdAttributeGlobalUsings.g.cs")))
            .IsTrue();
    }

    [Test]
    public async Task GenericForms_OnlyEmittedFromCSharp11()
    {
        var below = RunGenerator("public class Dummy { }", LanguageVersion.CSharp10);
        var belowText = below.GeneratedTrees
            .Single(_ => _.FilePath.EndsWith("IdAttribute.g.cs"))
            .ToString();
        await Assert.That(belowText.Contains("class IdAttribute<T>")).IsFalse();

        var above = RunGenerator("public class Dummy { }", LanguageVersion.CSharp11);
        var aboveText = above.GeneratedTrees
            .Single(_ => _.FilePath.EndsWith("IdAttribute.g.cs"))
            .ToString();
        await Assert.That(aboveText.Contains("class IdAttribute<T>")).IsTrue();
    }

    [Test]
    public async Task UseEmbeddedAttribute_NotSet_MarksNothing()
    {
        var runResult = RunGenerator("public class Dummy {}");

        await Assert.That(runResult.GeneratedTrees.Any(_ => _.FilePath.EndsWith("IdAttributeEmbedded.g.cs"))).IsFalse();
        await Assert.That(runResult.GeneratedTrees.Any(_ => _.ToString().Contains("Microsoft.CodeAnalysis.Embedded"))).IsFalse();
    }

    [Test]
    public async Task UseEmbeddedAttribute_True_MarksEveryAttribute()
    {
        var compilation = BuildCompilation("public class Dummy {}");
        var runResult = Driver(embed: true).RunGenerators(compilation).GetRunResult();

        var text = runResult.GeneratedTrees
            .Single(_ => _.FilePath.EndsWith("IdAttribute.g.cs"))
            .ToString();
        // Id, UnionId, IdTag and ExternalId, then Id<T> and the four generic UnionIds.
        var marks = text.Split('\n').Count(_ => _.Trim() == "[global::Microsoft.CodeAnalysis.Embedded]");
        await Assert.That(marks).IsEqualTo(9);
        await Assert.That(runResult.GeneratedTrees.Any(_ => _.FilePath.EndsWith("IdAttributeEmbedded.g.cs"))).IsTrue();
    }

    // An assembly that sees the internals of two projects using this analyzer sees two
    // copies of each attribute, so every [Id] it writes fails with CS0433. Where the
    // upstreams opt into [Embedded], the downstream sees only its own copies, whether
    // or not it opted in. On the 4.11 floor, which these tests compile with, the
    // generated EmbeddedAttribute has to mark itself as well, or it reaches the friend
    // and collides with the friend's own (CS0436).
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Attributes_StayPrivate_WhenTwoReferencesGrantInternalsVisibleTo(bool embed)
    {
        var source =
            """
            using System;
            using System.Diagnostics;

            [assembly: ExternalId(typeof(Process), nameof(Process.Id), "Process")]

            public class Consumer
            {
                [Id("Order")]
                public Guid Order { get; set; }

                [UnionId("Order", "Customer")]
                public Guid Either { get; set; }

                [Id<Consumer>]
                public Guid Self { get; set; }

                public void Copy(First.Message first, Second.Message second)
                {
                    Order = first.Subject;
                    Either = second.Subject;
                }
            }
            """;

        var (updated, generated) = RunDownstream(source, embed, Upstream("First"), Upstream("Second"));

        await Assert.That(generated.Contains("IdAttribute.g.cs")).IsTrue();
        await Assert.That(generated.Contains("IdAttributeEmbedded.g.cs")).IsEqualTo(embed);
        await Assert.That(Problems(updated)).IsEqualTo("");
    }

    // The price of [Embedded]: a friend assembly that does not reference this analyzer
    // can no longer borrow an upstream's copy through InternalsVisibleTo. The test
    // assembly is left out of its references, since it holds a copy of its own.
    [Test]
    public async Task Attributes_HiddenFromFriendWithoutTheAnalyzer()
    {
        var compilation = CSharpCompilation.Create(
            "Downstream",
            [CSharpSyntaxTree.ParseText("public class Consumer { [StrongIdAnalyzer.Id(\"Order\")] public System.Guid Order { get; set; } }")],
            [.. TrustedReferences.Where(_ => !_.EndsWith("StrongIdAnalyzer.Tests.dll")), Upstream("First")],
            new(OutputKind.DynamicallyLinkedLibrary));

        var errors = compilation
            .GetDiagnostics()
            .Where(_ => _.Severity == DiagnosticSeverity.Error)
            .Select(_ => _.Id)
            .Distinct();
        await Assert.That(string.Join(",", errors)).IsEqualTo("CS0234");
    }

    // The analyzer matches the attributes by name, so a tag on an upstream's member
    // still crosses into the downstream when the upstream's copy is embedded.
    [Test]
    public async Task Analyzer_ReadsTagsFromAnEmbeddedUpstream()
    {
        var source =
            """
            using System;

            public class Receiver
            {
                [Id("Customer")]
                public Guid Value { get; set; }

                public void Copy(First.Message message) => Value = message.Subject;
            }
            """;

        var (updated, _) = RunDownstream(source, embed: false, Upstream("First"));

        var options = new AnalyzerOptions([], new TestAnalyzerConfigOptionsProvider(new Dictionary<string, string>()));
        var diagnostics = await updated
            .SuppressStringTagHint()
            .WithAnalyzers([new IdMismatchAnalyzer()], options)
            .GetAnalyzerDiagnosticsAsync();
        await Assert.That(string.Join(",", diagnostics.Select(_ => _.Id))).IsEqualTo("SIA001");
    }

    // Polyfill's PolyUseEmbeddedAttribute, or the consumer's own definition. A second
    // one would merge as a partial declaration, but one that is not partial would not.
    [Test]
    public async Task SkipsEmbeddedAttribute_WhenCompilationDeclaresIt()
    {
        var source =
            """
            namespace Microsoft.CodeAnalysis
            {
                sealed class EmbeddedAttribute : System.Attribute
                {
                }
            }

            public class Consumer
            {
                [Id("Order")]
                public System.Guid Order { get; set; }
            }
            """;

        var (updated, generated) = RunDownstream(source, embed: true);

        await Assert.That(generated.Contains("IdAttributeEmbedded.g.cs")).IsFalse();
        await Assert.That(Problems(updated)).IsEqualTo("");
    }

    // Roslyn 4.14's AddEmbeddedAttributeDefinition() adds this exact text, as does
    // StringSyntaxAttributeAnalyzer with its own embedded option on. Either beside this
    // analyzer must not break the project.
    [Test]
    public async Task EmbeddedAttribute_MergesWithRoslynsDefinition()
    {
        var compilation = BuildCompilation("public class Consumer { [Id(\"Order\")] public System.Guid Order { get; set; } }");

        var driver = CSharpGeneratorDriver.Create(
            [new IdAttributeGenerator().AsSourceGenerator(), new RoslynEmbeddedAttributeGenerator().AsSourceGenerator()],
            parseOptions: new(LanguageVersion.Latest),
            optionsProvider: EmbedOptions(true));
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var updated, out var generatorDiagnostics);

        await Assert.That(generatorDiagnostics.Length).IsEqualTo(0);
        await Assert.That(Problems(updated)).IsEqualTo("");
    }

    sealed class RoslynEmbeddedAttributeGenerator :
        IIncrementalGenerator
    {
        public void Initialize(IncrementalGeneratorInitializationContext context) =>
            context.RegisterPostInitializationOutput(_ => _.AddSource(
                "Microsoft.CodeAnalysis.EmbeddedAttribute",
                """
                namespace Microsoft.CodeAnalysis
                {
                    internal sealed partial class EmbeddedAttribute : global::System.Attribute
                    {
                    }
                }
                """));
    }

    // A library that ran the generator with [Embedded] on, granting InternalsVisibleTo to
    // the Downstream assembly that RunDownstream compiles.
    static MetadataReference Upstream(string name)
    {
        var source =
            $$"""
            [assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Downstream")]

            namespace {{name}}
            {
                public class Message
                {
                    [Id("Order")]
                    public System.Guid Subject { get; set; }
                }
            }
            """;
        var compilation = CSharpCompilation.Create(
            name,
            [CSharpSyntaxTree.ParseText(source, new(LanguageVersion.Latest))],
            TrustedReferences.All,
            new(OutputKind.DynamicallyLinkedLibrary));
        Driver(embed: true).RunGeneratorsAndUpdateCompilation(compilation, out var updated, out _);

        using var stream = new MemoryStream();
        var emit = updated.Emit(stream);
        if (!emit.Success)
        {
            throw new($"{name} failed to compile:\n{string.Join('\n', emit.Diagnostics)}");
        }

        return MetadataReference.CreateFromImage(stream.ToArray());
    }

    static (Compilation Updated, string[] Generated) RunDownstream(
        string source,
        bool embed,
        params MetadataReference[] upstreams)
    {
        var compilation = CSharpCompilation.Create(
            "Downstream",
            [CSharpSyntaxTree.ParseText(source, new(LanguageVersion.Latest))],
            [.. TrustedReferences.All, .. upstreams],
            new(OutputKind.DynamicallyLinkedLibrary));
        var driver = Driver(embed).RunGeneratorsAndUpdateCompilation(compilation, out var updated, out _);
        var generated = driver
            .GetRunResult()
            .GeneratedTrees
            .Select(_ => Path.GetFileName(_.FilePath))
            .ToArray();
        return (updated, generated);
    }

    static GeneratorDriver Driver(bool embed) =>
        CSharpGeneratorDriver.Create(
            [new IdAttributeGenerator().AsSourceGenerator()],
            parseOptions: new(LanguageVersion.Latest),
            optionsProvider: EmbedOptions(embed));

    static TestAnalyzerConfigOptionsProvider EmbedOptions(bool embed)
    {
        var options = new Dictionary<string, string>();
        if (embed)
        {
            options["build_property.StrongIdAnalyzer_UseEmbeddedAttribute"] = "true";
        }

        return new(options);
    }

    // Every warning and error, one per line, so a failed assertion shows them all.
    static string Problems(Compilation compilation) =>
        string.Join(
            "\n",
            compilation
                .GetDiagnostics()
                .Where(_ => _.Severity >= DiagnosticSeverity.Warning)
                .Select(_ => $"{_.Id}: {_.GetMessage()}"));

    static GeneratorDriverRunResult RunGenerator(string source) =>
        RunGenerator(source, LanguageVersion.Latest);

    static GeneratorDriverRunResult RunGenerator(string source, LanguageVersion version)
    {
        var compilation = BuildCompilation(source, version);

        var driver = CSharpGeneratorDriver.Create(
            [new IdAttributeGenerator().AsSourceGenerator()],
            parseOptions: new(version));
        return driver.RunGenerators(compilation).GetRunResult();
    }

    static CSharpCompilation BuildCompilation(string source) =>
        BuildCompilation(source, LanguageVersion.Latest);

    static CSharpCompilation BuildCompilation(string source, LanguageVersion version) =>
        CSharpCompilation.Create(
            "Tests",
            [CSharpSyntaxTree.ParseText(source, new(version))],
            TrustedReferences.All,
            new(OutputKind.DynamicallyLinkedLibrary));
}
