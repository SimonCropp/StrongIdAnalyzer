namespace StrongIdAnalyzer.Benchmarks;

// The cross-assembly benchmarks flow members straight into members, one statement each.
// Real method bodies are mostly locals, lambdas, loops and calls into the BCL, and those
// reach paths the member-to-member shapes never touch: a local reference resolves its
// initializer and checks the method for writes to the local, a BCL argument resolves both
// sides against metadata, a lambda compares ids inside a query, and a foreach binds its
// variable to the collection's element tag.
//
// Everything lives in one long method so the per-local cost shows up against the size of
// the method it is declared in. Steps of 4x make the scaling legible: linear work grows
// 4x per step, work proportional to method size per local 16x.
//
// The source is clean, so Analyze reports nothing. Setup fails if it does: a diagnostic
// means the source no longer measures the paths it was written for.
[MemoryDiagnoser]
public class MethodBodyBenchmarks
{
    [Params(25, 100, 400)]
    public int Groups;

    Compilation compilation = null!;
    ImmutableArray<DiagnosticAnalyzer> analyzers;

    [GlobalSetup]
    public void Setup()
    {
        var tree = CSharpSyntaxTree.ParseText(BuildSource(Groups));
        var references = ((string) AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(_ => _.Length > 0)
            .Select(MetadataReference (_) => MetadataReference.CreateFromFile(_))
            .ToArray();

        var source = CSharpCompilation.Create(
            "MethodBodyBench",
            [tree],
            references,
            new(OutputKind.DynamicallyLinkedLibrary));

        // The generator supplies StrongIdAnalyzer.IdAttribute, as it does in a consumer.
        CSharpGeneratorDriver
            .Create(new IdAttributeGenerator())
            .RunGeneratorsAndUpdateCompilation(source, out compilation, out _);

        analyzers = [new IdMismatchAnalyzer()];

        var errors = compilation
            .GetDiagnostics()
            .Where(_ => _.Severity == DiagnosticSeverity.Error)
            .ToArray();
        if (errors.Length > 0)
        {
            throw new InvalidOperationException(
                "Benchmark source does not compile: " +
                string.Join(Environment.NewLine, errors));
        }

        var reported = Run();
        if (reported.Length > 0)
        {
            throw new InvalidOperationException(
                "Benchmark source is expected to be clean: " +
                string.Join(Environment.NewLine, reported));
        }
    }

    // See CrossAssemblyAnalyzerBenchmarks.Cleanup.
    [GlobalCleanup]
    public void Cleanup()
    {
        compilation = null!;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    // A clone, because the compilation caches its diagnostics after Setup's call and
    // would otherwise measure a lookup. WithAnalyzers binds a fresh copy too, so the
    // difference between the two is what the analyzer adds.
    [Benchmark(Baseline = true)]
    public int CompileOnly() =>
        compilation.Clone().GetDiagnostics().Length;

    [Benchmark]
    public int Analyze() =>
        Run().Length;

    ImmutableArray<Diagnostic> Run() =>
        compilation
            .WithAnalyzers(analyzers)
            .GetAnalyzerDiagnosticsAsync()
            .GetAwaiter()
            .GetResult();

    static string BuildSource(int groups)
    {
        var builder = new StringBuilder();
        builder.AppendLine(
            """
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Text;
            using StrongIdAnalyzer;

            public class Customer
            {
                public Guid Id { get; set; }
                public string Name { get; set; } = "";
                public List<Order> Orders { get; } = [];
                [Id<Order>]
                public List<Guid> OrderIds { get; } = [];
            }

            public class Order
            {
                public Guid Id { get; set; }
                public Guid CustomerId { get; set; }
                public string Name { get; set; } = "";
            }

            public interface ITarget
            {
                void ConsumeCustomer(Guid customerId);
                void ConsumeOrder(Guid orderId);
            }

            public class Target : ITarget, IDisposable
            {
                public void ConsumeCustomer(Guid customerId) { }
                public void ConsumeOrder(Guid orderId) { }
                public void Dispose() { }
            }

            public class Body
            {
                public void Run(Target target, Customer customer)
                {
                    var builder = new StringBuilder();
                    var names = new List<string>();
            """);
        for (var i = 0; i < groups; i++)
        {
            builder.AppendLine(
                $$"""
                          // group {{i}}
                          var customerId{{i}} = customer.Id;
                          target.ConsumeCustomer(customerId{{i}});
                          var name{{i}} = customer.Name.Trim();
                          names.Add(name{{i}});
                          builder.Append(name{{i}});
                          var count{{i}} = names.Count;
                          if (count{{i}} == 0 || name{{i}} == null)
                          {
                              Console.WriteLine(name{{i}});
                          }
                          var orderId{{i}} = customer.Orders.Where(_ => _.CustomerId == customerId{{i}}).Select(_ => _.Id).FirstOrDefault();
                          target.ConsumeOrder(orderId{{i}});
                          target.ConsumeCustomer(CustomerIdOf{{i}}(customer));
                          foreach (var id in customer.OrderIds)
                          {
                              target.ConsumeOrder(id);
                          }
                  """);
        }

        builder.AppendLine("    }");

        // Small members beside the long one, called from it: an expression-bodied return
        // of a convention-tagged member, a block with two returns, and an equality.
        for (var i = 0; i < groups; i++)
        {
            builder.AppendLine(
                $$"""
                      public Guid CustomerIdOf{{i}}(Customer customer) => customer.Id;

                      public Guid FirstOrderId{{i}}(Customer customer)
                      {
                          var order = customer.Orders.FirstOrDefault();
                          if (order is null)
                          {
                              return Guid.Empty;
                          }

                          return order.Id;
                      }

                      public bool Matches{{i}}(Order order, Guid customerId) => order.CustomerId == customerId;
                  """);
        }

        builder.AppendLine("}");
        return builder.ToString();
    }
}
