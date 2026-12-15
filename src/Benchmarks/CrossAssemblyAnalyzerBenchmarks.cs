namespace StrongIdAnalyzer.Benchmarks;

// Measures analyzer cost on a consumer compilation that references a library with
// non-trivial inheritance structure. Each call site in the consumer does
// `concrete.Id` property access plus a method call with a [Id]-tagged parameter —
// exercising EnumerateMemberChain (AllInterfaces + FindImplementationForInterfaceMember)
// on the source side. Compare against the indexed variant to see whether skipping
// that walk via a producer-emitted index attribute is worth the engineering cost.
[MemoryDiagnoser]
public class CrossAssemblyAnalyzerBenchmarks
{
    [Params(10, 100, 500)]
    public int CallSites;

    CSharpCompilation compilation = null!;
    ImmutableArray<DiagnosticAnalyzer> analyzers;

    [GlobalSetup]
    public void Setup()
    {
        var tpaReferences = ((string) AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(_ => _.Length > 0)
            .Select(MetadataReference (_) => MetadataReference.CreateFromFile(_))
            .ToArray();

        var libraryTree = CSharpSyntaxTree.ParseText(SourceBuilder.LibrarySource);
        var libraryCompilation = CSharpCompilation.Create(
            "BenchLib",
            [libraryTree],
            tpaReferences,
            new(OutputKind.DynamicallyLinkedLibrary));

        // Emit to a byte[] and reference via CreateFromImage so the consumer compilation
        // sees Customer/Order/Methods as metadata symbols, not source symbols. This is
        // the path a real consumer build takes against a NuGet-referenced library.
        using var stream = new MemoryStream();
        var emit = libraryCompilation.Emit(stream);
        if (!emit.Success)
        {
            throw new InvalidOperationException(
                "Library compilation failed: " +
                string.Join(Environment.NewLine, emit.Diagnostics));
        }

        var libraryReference = MetadataReference.CreateFromImage(stream.ToArray());

        var consumerTree = CSharpSyntaxTree.ParseText(SourceBuilder.BuildConsumer(CallSites));

        compilation = CSharpCompilation.Create(
            "BenchConsumer",
            [consumerTree],
            [.. tpaReferences, libraryReference],
            new(OutputKind.DynamicallyLinkedLibrary));

        analyzers = [new IdMismatchAnalyzer()];
    }

    // In process (--inProcess, since out-of-process restore fails on the Roslyn pin) every
    // case shares one heap. Without a full collection between cases, the garbage from
    // CompileOnly's clones made the Analyze case after it run 4-8x slower than on its own
    // (67 ms against 6.4 ms at 10 call sites), with no Gen0 collections at all.
    [GlobalCleanup]
    public void Cleanup()
    {
        compilation = null!;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    // Baseline: compiler work with no analyzer attached. Subtracting from Analyze
    // shows the marginal cost the analyzer itself adds. A clone, because a compilation
    // keeps its diagnostics after the first call, so every later iteration measured a
    // lookup. WithAnalyzers binds a fresh copy too, so the two do the same compiler work.
    [Benchmark(Baseline = true)]
    public int CompileOnly() =>
        compilation.Clone().GetDiagnostics().Length;

    [Benchmark]
    public int Analyze() =>
        compilation
            .WithAnalyzers(analyzers)
            .GetAnalyzerDiagnosticsAsync()
            .GetAwaiter()
            .GetResult()
            .Length;
}
