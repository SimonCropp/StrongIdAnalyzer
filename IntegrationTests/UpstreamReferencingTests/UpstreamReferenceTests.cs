// NOTE: deliberately no `using StrongIdAnalyzer;` directive — relies on the
// generator still emitting the `global using StrongIdAnalyzer;` even when
// the IdAttribute type is already visible via the UpstreamLib project
// reference (UpstreamLib grants InternalsVisibleTo to this assembly).
// EmbeddedUpstreamLib grants it too, but sets StrongIdAnalyzer_UseEmbeddedAttribute,
// so its copies stay hidden: were they visible, every [Id] here would be ambiguous
// with UpstreamLib's (CS0433).
public class UpstreamReferenceTests
{
    [Test]
    public void IdAttribute_Resolves_FromUpstream()
    {
        var holder = new UpstreamIdHolder { Reference = System.Guid.NewGuid() };
        Consume(holder.Reference);
    }

    [Test]
    public void IdAttribute_Constructable_WithoutExplicitUsing() =>
        _ = new IdAttribute("Order");

    [Test]
    public async Task GeneratedIdAttribute_ResolvesToUpstreamAssembly()
    {
        // The attribute type must come from UpstreamLib, not a re-emission in
        // this assembly — confirms the generator skipped emission but kept the
        // global using.
        var attributeType = typeof(IdAttribute);
        var upstreamAssembly = typeof(UpstreamIdHolder).Assembly;
        await Assert.That(attributeType.Assembly).IsEqualTo(upstreamAssembly);
    }

    [Test]
    public void IdAttribute_FromEmbeddedUpstream_TagFlows()
    {
        var holder = new EmbeddedIdHolder { Reference = System.Guid.NewGuid() };
        Consume(holder.Reference);
    }

    // The property reaches the generator only through the props file the package
    // ships, so this is also the check that the package carries it.
    [Test]
    public async Task EmbeddedUpstream_MarksItsAttributes()
    {
        var attribute = typeof(EmbeddedIdHolder).Assembly.GetType("StrongIdAnalyzer.IdAttribute")!;
        var marks = attribute
            .GetCustomAttributes(false)
            .Select(_ => _.GetType().FullName);
        await Assert.That(marks.Contains("Microsoft.CodeAnalysis.EmbeddedAttribute")).IsTrue();
    }

    static void Consume([Id("Order")] System.Guid value)
    {
    }
}
