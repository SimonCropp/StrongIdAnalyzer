# <img src="/src/icon.png" height="30px"> StrongIdAnalyzer

[![Build status](https://github.com/SimonCropp/StrongIdAnalyzer/actions/workflows/build.yml/badge.svg)](https://github.com/SimonCropp/StrongIdAnalyzer/actions/workflows/build.yml)
[![NuGet Status](https://img.shields.io/nuget/v/StrongIdAnalyzer.svg?label=StrongIdAnalyzer)](https://www.nuget.org/packages/StrongIdAnalyzer/)

Roslyn analyzer that prevents primitive ID values (`Guid`, `int`, `string`, etc.) from being crossed between domain types at compile time. Tag each ID declaration with `[Id<Customer>]`, `[Id<Order>]`, ... and the analyzer flags any assignment or argument that mixes them up.

This targets the same problem as [`StronglyTypedId`](https://github.com/andrewlock/StronglyTypedId) but without generating wrapper struct types — the runtime type stays as the primitive, so serializers, ORMs, and transport layers need no changes. The whole enforcement lives in a compile-time attribute or a naming convention.

**See [Milestones](../../milestones?state=closed) for release notes.**


## The problem

Primitive ID types give the compiler nothing to check. Two `Guid`s from two different entities look identical to it:

<!-- snippet: BuggyExample -->
<a id='snippet-BuggyExample'></a>
```cs
public class Customer
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
}

public class Order
{
    public Guid Id { get; set; }
    public Guid CustomerId { get; set; }
    public decimal Amount { get; set; }
}

public class OrderService
{
    Dictionary<Guid, Order> orders = [];

    // BUG: Parameter is named 'orderId' but caller passes a CustomerId.
    // The compiler can't catch this because both are just Guid.
    public decimal GetOrderAmount(Guid orderId) =>
        orders[orderId].Amount;
}

public static class BuggyUsage
{
    public static decimal Run(OrderService service, Order order) =>
        // BUG: Passing CustomerId where OrderId is expected.
        service.GetOrderAmount(order.CustomerId);
}
```
<sup><a href='/src/StrongIdAnalyzer.Tests/Samples.cs#L19-L51' title='Snippet source file'>snippet source</a> | <a href='#snippet-BuggyExample' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The bug is the call to `service.GetOrderAmount(order.CustomerId)` — a customer's `Guid` is passed into a method expecting an order's `Guid`. Both are `Guid`, so the compiler is happy; at runtime the caller gets a `KeyNotFoundException`, or worse, if the `Guid` coincidentally hits a populated dictionary, silently wrong data.


### A more insidious variant

<!-- snippet: SilentMismatch -->
<a id='snippet-SilentMismatch'></a>
```cs
public class Product
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
}

public class EntityLookup
{
    Dictionary<Guid, Customer> customers = [];
    Dictionary<Guid, Product> products = [];

    // Caller intends to look up an order, but this method silently
    // reports it as something else or "Unknown" — no exception, just wrong behavior.
    public string DescribeEntity(Guid id)
    {
        if (customers.TryGetValue(id, out var c))
        {
            return $"Customer: {c.Name}";
        }

        if (products.TryGetValue(id, out var p))
        {
            return $"Product: {p.Name}";
        }

        return "Unknown";
    }
}
```
<sup><a href='/src/StrongIdAnalyzer.Tests/Samples.cs#L53-L84' title='Snippet source file'>snippet source</a> | <a href='#snippet-SilentMismatch' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->


## The fix

Tag every primitive ID with `[Id<TDomain>]`, naming the domain type it identifies. The analyzer then refuses to cross the streams:

<!-- snippet: FixedExample -->
<a id='snippet-FixedExample'></a>
```cs
public class TypedCustomer
{
    [Id<Customer>]
    public Guid Id { get; set; }

    public string Name { get; set; } = "";
}

public class TypedOrder
{
    // [Id("Order")] / [Id("Customer")] are inferred by naming convention — no attributes needed.
    public Guid Id { get; set; }

    public Guid CustomerId { get; set; }

    public decimal Amount { get; set; }
}

public class TypedOrderService
{
    Dictionary<Guid, TypedOrder> orders = [];

    public decimal GetOrderAmount(Guid orderId) =>
        orders[orderId].Amount;
}

public static class FixedUsage
{
    public static decimal Run(TypedOrderService service, TypedOrder order) =>
        // Compile-time SIA001: passing a [Id("Customer")] Guid to an [Id("Order")] parameter.
        service.GetOrderAmount(order.CustomerId);
}
```
<sup><a href='/src/StrongIdAnalyzer.Tests/Samples.cs#L86-L121' title='Snippet source file'>snippet source</a> | <a href='#snippet-FixedExample' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The `IdAttribute` is source-generated into the consuming compilation — no runtime dependency on any attributes assembly. Install the analyzer package and start tagging.

The generated declarations are written in syntax any C# compiler accepts, so a project on an older `LangVersion` — including the C# 7.3 that `netstandard2.0` and .NET Framework target frameworks default to — compiles as-is. Two conveniences are language-version gated:

 * **C# 10+** gets a `global using StrongIdAnalyzer;`. Below that, add `using StrongIdAnalyzer;` to the files that tag declarations.
 * **C# 11+** gets the generic attribute forms, `[Id<Customer>]` and `[UnionId<Customer, Order>]`. These are the preferred forms: the compiler checks the type exists, and renaming it updates every tag. [SIA009](docs/SIA009.md) and [SIA010](docs/SIA010.md) flag string tags that name types in scope.

The string forms, `[Id("Customer")]` and `[UnionId("Customer", "Order")]`, work at every language version. Use them below C# 11, or for a domain that has no type to name (an id from an external system, or a tag like `"Person"` deliberately broader than any one type).


## Alternatives, and why this one

The "cross-wired IDs" problem has three established families of solutions in .NET. Each makes a different trade between enforcement strength, runtime cost, and integration effort.

### 1. Hand-rolled wrapper types

A `readonly record struct CustomerId(Guid Value)` per domain type. Conversions are explicit; the compiler enforces type separation with no analyzer needed.

* **Pros:** strongest guarantee — a `Guid` cannot flow into a `CustomerId` slot without an explicit cast. Works uniformly at runtime and compile time (deserialization that produces the wrong wrapper is a serialization bug, not a silent identity mixup).
* **Cons:**
   * **Every library in the stack has to learn the type.** EF Core won't map `CustomerId` to a column without a `ValueConverter`. System.Text.Json won't read or write it without a `JsonConverter`. ASP.NET Core route/query/form binding needs a `TypeConverter` or custom `IModelBinder`. Dapper needs an `ITypeHandler`. gRPC/Protobuf needs a custom serializer or a `.proto` message. Logging producers, cache serializers, hash keys, OpenTelemetry tags, Swagger schemas, and message-bus contracts each need their own adapter. The cost is paid *per wrapper type × per integration*.
   * **Primitives can no longer cross domain boundaries.** The wrapper definitions have to live somewhere every consumer can reference — typically a shared `Domain.Core` / `SharedKernel` assembly. Independent bounded contexts that previously exchanged `Guid`s across a boundary now share a type dependency; services that serialize to a wire format outside the team's control (legacy SOAP, a partner's REST API, a third-party queue) still have to round-trip through the primitive and re-wrap, so the guarantee disappears at the edges anyway.
   * **High cost to retrofit.** Introducing a wrapper into an existing codebase touches every call site that reads or passes the ID. Equality, `ToString()`, comparison, and debugger display all change shape; a column type change may require a database migration or at minimum a regenerated EF model snapshot.
* **Best fit:** greenfield domain models where the team controls the full stack end-to-end and the ceremony is worth the permanent guarantee.

### 2. Source-generated wrapper types

Libraries like [`StronglyTypedId`](https://github.com/andrewlock/StronglyTypedId) (Andrew Lock) and [`Vogen`](https://github.com/SteveDunn/Vogen) (Steve Dunn) automate family #1. Declaring `[StronglyTypedId] public partial record struct CustomerId;` triggers the generator to emit the struct, equality, converters, and integration glue.

* **Pros:** same runtime guarantee as hand-rolling with a fraction of the boilerplate. Generators ship converters for the *common* stacks out of the box — EF Core, Dapper, System.Text.Json, Newtonsoft, Swashbuckle.
* **Cons:**
   * **The wrapper type is still a custom type at runtime.** The integration surface is smaller than hand-rolling (the generator writes the common converters) but not zero — any stack the generator doesn't target needs a hand-written adapter. "Does the serializer / ORM / binder / cache / bus know about `CustomerId`?" becomes a checklist item for every new dependency.
   * **Same domain-coupling problem as #1.** The generated wrapper types have to be visible to every project that touches the ID. Two services that were previously decoupled via a primitive `Guid` on a message contract now need a shared types assembly — or they marshal through the primitive at the boundary and lose the guarantee on the wire.
   * **Big-bang migration.** Converting a primitive-ID codebase to wrappers is an all-or-nothing change across every call site — half-adoption is impossible because a `CustomerId` and a `Guid` don't implicitly convert.
* **Best fit:** new projects, or projects already paying the migration cost to get the runtime-level guarantee where the integration stack falls inside the generator's supported surface.

### 3. Nominal type aliases / phantom types

C# 12 `using CustomerId = System.Guid;` at file scope, or generic `Id<Customer>` phantom types. Both *look* like type safety but aren't — the aliases are structural (a `CustomerId` is still exactly a `Guid` to the compiler), and phantom types degrade to primitives across API boundaries that aren't generic-aware.

* **Pros:** zero runtime cost, zero integration friction.
* **Cons:** no actual enforcement. The compiler treats `CustomerId` and `OrderId` as the same type. Useful as documentation, not as a guarantee.
* **Best fit:** readability, not correctness.

### 4. This project — compile-time tagging

`[Id<Customer>]` on the primitive itself. The analyzer enforces separation at build time; the runtime type stays `Guid`/`int`/`string`.

* **Pros:**
   * **No new runtime type — the primitive stays a primitive.** EF Core columns, JSON payloads, ASP.NET binders, Dapper parameters, `Dictionary<Guid, …>`, and every serializer, logger, cache, and message bus already in the stack keep working unchanged. No `ValueConverter`s, no `JsonConverter`s, no `IModelBinder`s, no per-wrapper-type adapters.
   * **No shared-type coupling between domains.** Two bounded contexts (or two services) can each tag a `Guid Id` with a local `[Id("...")]` independently and still exchange the value as a plain `Guid` across any boundary — no shared `Domain.Core` assembly, no wire-format adapter. The id is metadata on the declaration; the wire sees only the primitive.
   * **Incremental adoption.** Tag the declarations that matter, ignore the rest. No big-bang refactor — a codebase can go from zero tagged IDs to partially tagged to fully tagged without ever being in a broken state. Naming convention covers the common `Id` / `XxxId` case so most declarations need no attribute at all.
   * **Inheritance and interface hierarchies are modeled** (see [Inheritance and covariant Id tagging](#inheritance-and-covariant-id-tagging)) — covariant id sets mean `child.Id` satisfies parameters tagged for either the derived or base type.
* **Cons:** enforcement is **compile-time only**. A `Guid` deserialized from an untrusted source isn't checked; flow through `object` / `dynamic` / reflection isn't tracked; expressions like ternaries, casts, and locals are intentionally `Unknown` (see [Sources the analyzer can resolve](#sources-the-analyzer-can-resolve)) to keep noise low, which means a few code shapes slip through. Where a runtime guarantee is required regardless of the code path, use family #1 or #2 instead.
* **Best fit:** existing codebases where wrapper types would require a sprawling migration, or teams that want the compile-time catch without changing their serialization, ORM, or transport stack.


### Picking between them

| Need | Pick |
| --- | --- |
| Runtime guarantee that survives deserialization, reflection, and `object`-typed flows | #1 or #2 |
| New project, willing to pay integration cost up front | #2 |
| Existing project, want compile-time catch without touching serialization/ORM/transport | **this** |
| Documentation only, no real enforcement | #3 |

This analyzer is deliberately complementary to families #1 and #2 — not a replacement. For teams that have evaluated the cost of introducing wrapper types across a large existing codebase and decided it isn't worth paying, this is the alternative that provides most of the catch without the migration. Projects already running wrapper types (hand-rolled, `StronglyTypedId`, `StrongTypedId`, `Vogen`) can opt in to [wrapper-type support](#wrapper-types-opt-in) so the analyzer treats each wrapper as an id and checks the seams where wrappers meet primitives — useful while migrating in either direction, and when the wrappers live in an assembly that cannot change.


## Naming conventions

Most declarations don't need an explicit `[Id("...")]` — the analyzer infers an id from two naming rules. Whatever falls through the rules stays untagged (no id, no diagnostic) until an explicit attribute is added.


### The two rules

1. **`Id` on a type** — a property or field named exactly `Id` gets the **containing type's name** as its id.

    ```cs
    public class Customer
    {
        // id: "Customer"
        public Guid Id { get; set; }
    }
    ```

2. **`<Xxx>Id`** — a property, field, **or** parameter whose name ends in `Id` gets the prefix as its id. The first character is upper-cased so camelCase parameters line up with PascalCase members.

    ```cs
    // id: "Customer"
    public Guid CustomerId { get; set; }

    // id: "Order" (first char upper-cased)
    public void Handle(Guid orderId) { }

    // id: "Shipment"
    public Guid ShipmentId;
    ```

    The prefix is the whole identifier minus the trailing `Id` — `OldCustomerId` resolves to `"OldCustomer"`, not `"Customer"`.

### Field underscore prefixes

A field's leading underscores are punctuation, not part of its name, so they are stripped before either rule runs. What follows the prefix is camelCase by that same convention, so its first character is upper-cased.

```cs
public class Customer
{
    // id: "Customer" — `_id` reads as `Id` under rule 1
    Guid _id;

    // id: "Order" — `_orderId` reads as `OrderId` under rule 2
    Guid _orderId;
}
```

This applies to fields only: a leading underscore has no established meaning on a property, and on a parameter it marks a discard. A field with nothing but underscores (`_`) has no name left to match and gets no id.

### What does *not* get a convention id

- **Parameters named exactly `id`** — rule 1 doesn't apply to parameters (a bare `id` has no containing-type equivalent, and parameters should be name-driven so method signatures read cleanly). Write `orderId`, or add `[Id<Order>]` explicitly.
- **Names that are exactly `Id`** (on parameters) or shorter than 3 characters under rule 2 — so a property literally named `Id` only matches rule 1, never rule 2.
- **Anonymous-type properties under rule 1** — a bare `Id` on `new { Id = x }` would map to a synthesized `<>f__AnonymousType*` name, which is meaningless as an id. Rule 2 still applies (`new { CustomerId = x }` reads as `"Customer"`), so values projected through anonymous types in LINQ pipelines or EF `HasIndex` expressions keep flowing the right id downstream. Writes **into** anonymous-type properties never produce a diagnostic — there's no fix site, since anon members can't carry `[Id]`.
- **Indexers** — `this[Guid id]` never participates.
- **Implicitly-declared fields** — backing fields, primary-constructor capture fields, and similar compiler-synthesized members.
- **Members declared in referenced metadata** — BCL and third-party members (`Diagnostic.Id`, `EventArgs`, …) never receive a convention id from their *name*. If it were otherwise, any library property named `Id` would suddenly carry an id the user can't change. At an access site such as `product.Id` the receiver's static type can still contribute its name (see "Inheritance and covariant Id tagging"), but only for types outside the [suppression lists](#suppressing-namespaces-and-assemblies) — a domain type in another project of the same solution keeps its id, while `Microsoft.Graph.Models.User` contributes nothing. To tag a library member deliberately, use [`[assembly: ExternalId]`](#tagging-members-of-referenced-assemblies).


### Precedence

When resolving a symbol's id set, the analyzer consults these sources in order and stops at the first that produces an id:

1. **`[assembly: ExternalId(...)]` mapping** for the symbol's declaring type, one of its bases, or one of its interfaces (see "Tagging members of referenced assemblies" below) — the consumer's own word about a member it does not own, so it precedes even an attribute on the member.
2. **Explicit `[Id]` / `[UnionId]`** directly on the symbol.
3. **Inherited explicit attribute** via the property's override / interface-implementation chain, or the parameter's matching slot on overridden / implemented methods.
4. **Record primary-constructor bridge** — a synthesized property takes its parameter's attribute, and the parameter takes a `[property: Id]` written on its synthesized property (see "Record primary-constructor parameters" below).
5. **Wrapper type** (opt-in, see "Wrapper types" below) — the symbol's declared type is a recognised wrapper, it is a wrapper's value member, or it is a wrapper's constructor / factory parameter.
6. **Naming convention** (rules 1 and 2 above).

At access sites (`child.Id`), covariant receiver-type walking unions the current level's ids with every parent-type id between the receiver type and the declaring type — see "Inheritance and covariant Id tagging".


### Interaction with diagnostics

- **SIA004** only fires for rule 1 collisions — two `public Guid Id` declarations on different types both claiming the same type name. Rule 2 collisions across types are the *intended* matching behavior (`Order.CustomerId` and `Invoice.CustomerId` both referring to "Customer").
- **SIA005** (redundant `[Id]`) fires only when an explicit `[Id("X")]` exactly equals the id the member would resolve to without it — including the suffix rule when it is enabled, and never when the attribute is what makes the inference land on `"X"` in the first place (see "Suffix inference and SIA005"). It ships a fixer that removes the attribute.

### Overriding the convention

Any `[Id<T>]` / `[UnionId<T1, T2>]` (or string form) on the symbol wins over the convention, so the id can be broadened, narrowed, or renamed at will:

```cs
public class Customer
{
    // overrides the "Customer" convention id; the string form, as no Person type exists
    [Id("Person")]
    public Guid Id { get; set; }
}
```

### Suffix inference (opt-in)

Member names frequently carry a qualifier prefix — parameters like `sourceProductId`, `targetProductId`, `oldOrderId`, `newOrderId`, or properties on command / DTO types like:

```cs
public class DuplicateProductCommand
{
    public Guid SourceProductId { get; set; }
    public Guid TargetProductId { get; set; }
    public string NewName { get; set; }
}
```

Under rule 2 the whole prefix becomes the id (`SourceProductId` → `"SourceProduct"`), which is almost never what the user means: the intent is usually `"Product"`, with `Source` / `Target` purely disambiguating two members of the same domain.

Enable the opt-in suffix rule in `.editorconfig` to have the analyzer pick an **upper-case-delimited tail of the name before `Id`** as the id, *but only if that tail is a known id in the compilation* — preferring the longest matching tail:

```editorconfig
[*.cs]
strongidanalyzer.infer_suffix_ids = true
```

With the flag on:

```cs
public class Product
{
    // id: "Product" (rule 1)
    public Guid Id { get; set; }
}

// Both properties resolve to "Product"; assigning a Product.Id to either is clean.
public class DuplicateProductCommand
{
    public Guid SourceProductId { get; set; }
    public Guid TargetProductId { get; set; }
    public string NewName { get; set; }
}

// Same rule applies to parameters.
public void DuplicateProduct(Guid sourceProductId, Guid targetProductId, string newName) { }

var product = new Product();
DuplicateProduct(product.Id, product.Id, "n"); // OK
```

#### How the match works

For any property, field, or parameter whose name ends in `Id`:

1. Take the **whole prefix** (everything before the trailing `Id`) as the first candidate. If it's in the compilation's **known-id set** (any id produced by rule 1, or an explicit `[Id]` / `[UnionId]` / `[return: Id]` anywhere in the source), accept it. Rule 2 (`XxxId` naming) does *not* contribute to the known-id set — otherwise the member being analyzed would add its own whole-prefix as a known id and match itself.
2. Otherwise, step forward to the next upper-case boundary — each step shortens the candidate by one upper-case-delimited word. Accept the first candidate that's in the known-id set.
3. If no candidate matches, fall through to rule 2 (the whole-name rule) unchanged.

Longest-first means an exact whole-prefix tag always wins over an inner word: `AccessGroupId` with both `AccessGroup` and `Group` known resolves to `"AccessGroup"`. The descent only kicks in when the whole prefix isn't a known id: `productOrderId` with `Product` and `Order` known (but no `ProductOrder`) resolves to `"Order"`, and `templateExternalObjectId` with `ExternalObject` known (but no `TemplateExternalObject` and no `Object`) resolves to `"ExternalObject"`.

The known-id constraint is deliberate — without it, every `hashedId`, `rawId`, `validId` in the codebase would start getting tagged on the last word, producing noise. Restricting to words that are *already* ids in the project means the rule only fires where the intent is unambiguous.

#### Examples

| Member name                | Flag off (rule 2)        | Flag on, `Product` known         | Flag on, nothing known  |
|----------------------------|--------------------------|----------------------------------|-------------------------|
| `ProductId` / `productId`  | `"Product"`              | `"Product"` (rule 2)             | `"Product"` (rule 2)    |
| `SourceProductId`          | `"SourceProduct"`        | `"Product"`                      | `"SourceProduct"`       |
| `templateExternalObjectId` (with `ExternalObject` known) | `"TemplateExternalObject"` | `"ExternalObject"` — `"Object"` unknown, walks back to match | `"TemplateExternalObject"` |
| `rawProductBytesId`        | `"RawProductBytes"`      | `"RawProductBytes"` — no known candidate tail | `"RawProductBytes"` |
| `productOrderId` (`Product`/`Order` known, not `ProductOrder`) | `"ProductOrder"` | `"Order"` — descends past unknown whole prefix | `"ProductOrder"` |
| `AccessGroupId` (both `AccessGroup` and `Group` known) | `"AccessGroup"` | `"AccessGroup"` — longest match wins | `"AccessGroup"` |
| `HashedId`                 | `"Hashed"`               | `"Hashed"` (no prefix; rule 2)   | `"Hashed"`              |

Explicit `[Id("...")]` / `[UnionId(...)]` on the member still wins over the suffix rule — same precedence as the other naming-convention rules.

With the flag off, a SIA001 that the suffix rule would clear says so. The message ends with `Alternatively, set strongidanalyzer.infer_suffix_ids = true in .editorconfig, which infers [Id<ExternalObject>] from 'templateExternalObjectId'.` The hint appears only when the re-read ids actually resolve the mismatch.

#### Suffix inference and SIA005

SIA005 asks one question: *would deleting this attribute leave the same id behind?* With the flag on, that has to be answered against the suffix rule too, and an explicit attribute is itself part of the known-id set — so the check evaluates the id as if the attribute were already gone.

```cs
public class Product
{
    public Guid Id { get; set; }
}

public class Slot
{
    // SIA005: the suffix rule already infers "Product" here.
    [Id("Product")]
    Guid _sourceProductId;

    // No diagnostic: "SourceProduct" is known ONLY because of this attribute.
    // Remove it and the id descends to "Product" — the attribute is load-bearing.
    [Id("SourceProduct")]
    Guid _otherProductId;
}
```

The second case flips to SIA005 as soon as something else vouches for `"SourceProduct"` — a `SourceProduct` type with an `Id` member, or another declaration carrying the same explicit id — because then the whole-prefix candidate survives the attribute's removal.

#### What the flag does not change

- Local variables — `var sourceProductId = ...;` is still `Unknown`. Locals are temporary containers whose real identity comes from the right-hand side (`Guid.NewGuid()`, an untagged input, a tagged property…); tagging by local name would invent identities the RHS can't back up and produce false SIA001 noise. Flow an id through a local by assigning from a tagged source (properties, parameters, `[return: Id]` methods, or `foreach` over a tagged collection) — the existing source-resolution rules already propagate the id.
- Method names — `GetSourceProductId()` and similar don't get suffix-inferred. Method names describe behavior (`Get`, `Find`, `Build`), not data, so treating the leading word as a qualifier would be noisy. Apply `[return: Id("Product")]` to tag the return type explicitly.
- Codefixes — SIA001/SIA002/SIA003 still offer the add-`[Id]` and rename fixes; the rename fix may propose stripping the qualifier (e.g. `SourceProductId` → `ProductId`), which is a lossy rename — decline the rename fix when the qualifier is meaningful.
- Referenced metadata — members from BCL / third-party libraries never receive a convention id, suffix-inferred or otherwise.


## Diagnostics

Each rule has its own page with the message anatomy, every fix option, and the cases where it deliberately stays silent. The page URL is also the diagnostic's help link, so IDEs and SARIF output point straight at it.

| ID                        | Severity | Code fix | Summary                                                                 |
|---------------------------|----------|----------|-------------------------------------------------------------------------|
| [SIA001](docs/SIA001.md)  | Warning  | Yes      | Both sides tagged with different `[Id]` values                          |
| [SIA002](docs/SIA002.md)  | Warning  | Yes      | Source missing `[Id]`; target has one                                   |
| [SIA003](docs/SIA003.md)  | Warning  | Yes      | Source has `[Id]`; target missing one                                   |
| [SIA004](docs/SIA004.md)  | Error    | —        | Two `public Guid Id` declarations collide under the naming convention   |
| [SIA005](docs/SIA005.md)  | Warning  | Yes      | `[Id("x")]` is redundant — the member already carries `"x"` without it   |
| [SIA006](docs/SIA006.md)  | Warning  | Yes      | `[UnionId("x")]` with a single option should be `[Id("x")]`             |
| [SIA007](docs/SIA007.md)  | Error    | —        | `[Id]` / `[UnionId]` tag is empty or whitespace                         |
| [SIA008](docs/SIA008.md)  | Error    | —        | `[assembly: ExternalId]` names a missing member or supplies no id       |
| [SIA009](docs/SIA009.md)  | Warning  | Yes      | `[Id("X")]` names a type in scope and should be `[Id<X>]`               |
| [SIA010](docs/SIA010.md)  | Warning  | Yes      | `[UnionId("X", "Y")]` names types in scope and should be `[UnionId<X, Y>]` |


### Reading a diagnostic

Every message names both declarations involved, states the attribute to write, and says where to write it, so the build log alone is enough to act on — no IDE hover required:

```
SIA002: property 'Order.CustomerRef' has no [Id] but flows to parameter 'customerId' of 'Customers.Load', which is [Id<Customer>]. Fix: add [Id<Customer>] to property 'Order.CustomerRef' (line 12).
```

The location in the `Fix:` clause is the *declaration* to edit, which is often not where the warning is reported. `(line 12)` means the same file as the warning; a declaration elsewhere is given as `(D:\src\Order.cs:12)`. Equality checks read `is compared with` instead of `flows to`. The attribute in the `Fix:` clause is the generic form when it would compile at the declaration (C# 11+, and the id names exactly one non-generic, non-static type in scope there), otherwise the string form. The ids each side currently carries are rendered the same way, checked at the warning's position, so an id with no type in scope (an external system's, or one from `[assembly: ExternalId]`) stays `[Id("…")]`. MSBuild appends each rule's help link after the message, so the build log also carries the URL of the rule's page.

The mechanically-fixable rules can be applied across a project from the command line, without an IDE, because the code fixes ship inside the analyzer package:

```
dotnet format analyzers --diagnostics SIA002 SIA003 SIA005 SIA006 SIA009 SIA010
```

SIA001 is left out on purpose: it has two competing fixes (retag the target, or pass a different value) and only a human can tell which one is the bug. See [SIA001](docs/SIA001.md).


### Using with AI coding agents

The messages and the per-rule pages are written so an agent reading a build log can act without further context. The failure mode to guard against is an agent making a warning disappear rather than fixing the bug it reports: suppressing with `#pragma`, deleting the `[Id]` from the tagged side, or widening to `[UnionId]`. The block below is ready to paste into a consumer repository's `AGENTS.md` or `CLAUDE.md` to head that off:

```md
## StrongIdAnalyzer (SIA001–SIA010)

This project uses StrongIdAnalyzer to stop primitive ids (Guid/int/string) from
being mixed between domains. Ids are tagged with `[Id<Customer>]` (or
`[Id("Customer")]` when no `Customer` type is in scope) or inferred from names: a member named `Id` takes its declaring type's name, `CustomerId`
takes `Customer`. Each warning names both declarations, ends with a `Fix:`
clause giving the attribute to write and the line to write it on, and links to
https://github.com/SimonCropp/StrongIdAnalyzer/blob/main/docs/<ID>.md.

- SIA001 (mismatch): a value tagged one domain flows into a target tagged
  another. Decide which side is wrong. Either retag/rename the target, or pass
  the right value. This is the analyzer catching a real bug; never suppress it
  and never remove the source's tag to silence it.
- SIA002 (source untagged): add the attribute from the `Fix:` clause to the
  source declaration, or rename it to `<Domain>Id`.
- SIA003 (target untagged): add the attribute from the `Fix:` clause to the
  target declaration, or rename it to `<Domain>Id`. Do not remove the source's
  tag.
- SIA004 (two `Id` members on same-named types): add an explicit `[Id("...")]`
  with a distinct value to one of them.
- SIA005 (redundant `[Id]`): delete the attribute.
- SIA006 (single-option `[UnionId]`): replace with `[Id]`.
- SIA007 (empty tag): supply the domain name.
- SIA008 (`[assembly: ExternalId]` cannot apply): fix the member name (prefer
  `nameof`) or supply the domain name.
- SIA009 (`[Id("X")]` where `X` is a type): replace with `[Id<X>]`.
- SIA010 (`[UnionId("X", "Y")]` where each is a type): replace with `[UnionId<X, Y>]`.

Apply the mechanical fixes without an IDE:

    dotnet format analyzers --diagnostics SIA002 SIA003 SIA005 SIA006 SIA009 SIA010

Literals, locals, and untagged method results (`Guid.NewGuid()`, `Guid.Empty`)
are deliberately not tracked; do not add tags to make them tracked.
`[UnionId("A", "B")]` is for members that accept several domains, not a way to
make a mismatch pass. A member of a referenced assembly (an SDK's `User.Id`)
cannot carry `[Id]`; tag it from this project with
`[assembly: ExternalId(typeof(T), nameof(T.Member), "Domain")]` rather than
suppressing the warning.
```


## `[UnionId(...)]`

Sometimes a member legitimately accepts any one of several domain types — a generic lookup helper, a cache key that can be either a Customer or a Product. The package ships `[UnionId("Customer", "Product")]` for that case.

Two values are **compatible** when their id sets overlap on at least one entry:

| Source                           | Target                                  | Compatible?     |
|----------------------------------|------------------------------------------|-----------------|
| `[UnionId("Customer","Product")]`| `[UnionId("Customer","Product")]`        | yes (full)      |
| `[UnionId("Customer","Product")]`| `[UnionId("Customer","Order")]`          | yes (`Customer`)|
| `[UnionId("Customer","Product")]`| `[Id("Product")]`                        | yes             |
| `[Id("Product")]`                | `[UnionId("Customer","Product")]`        | yes             |
| `[UnionId("Customer","Product")]`| `[UnionId("Order","Supplier")]`          | **no** → SIA001 |

A `[UnionId("x")]` with a single option is always a mistake — use `[Id("x")]`. SIA006 flags it and ships a fixer that rewrites the attribute in place.


## Inheritance and covariant Id tagging

A property (or field) named `Id` inherited from a base type carries ids from **every** level of the chain its receiver walks — the base type's id **and** the derived type's id. At an access site like `child1.Id`, the id set is the union of:

 * Every explicit `[Id("...")]` found on the property, its `override` chain, and its interface impls.
 * Every naming-convention id for types in the receiver's static-type chain between the receiver type and the member's declaring type (inclusive), where the member was not redeclared. Types in a [suppressed namespace or assembly](#suppressing-namespaces-and-assemblies) contribute nothing — an SDK's base classes are not domain types.

Matching rules use set containment — a single-id parameter is satisfied if its id appears anywhere in the source's set. So given `public static void Foo(Guid child1Id, Guid baseId)`:

 * `Foo(child1.Id, child1.Id)` is **OK** — `child1.Id`'s set `{"Child1", "Base"}` covers both `"Child1"` and `"Base"`.
 * `Foo(child2.Id, child2.Id)` fires **SIA001 on the first argument only** — `{"Child2", "Base"}` covers `"Base"` but not `"Child1"`.

The same semantics work across four common shapes:

### Abstract class + explicit `[Id]` on every level

<!-- snippet: InheritanceAbstractClassExplicit -->
<a id='snippet-InheritanceAbstractClassExplicit'></a>
```cs
namespace InheritanceAbstractClassExplicit
{
    // Explicit [Id(...)] values match what the convention would infer, so SIA005
    // would warn on each one.
    public abstract class Base
    {
        [Id<Base>]
        public abstract Guid Id { get; set; }
    }

    public class Child1 : Base
    {
        [Id<Child1>]
        public override Guid Id { get; set; }
    }

    public class Child2 : Base
    {
        [Id<Child2>]
        public override Guid Id { get; set; }
    }

    public static class Usage
    {
        public static void Foo(Guid child1Id, Guid baseId) { }

        public static void Run()
        {
            var child1 = new Child1();
            // OK: child1.Id is tagged {"Child1","Base"}
            Foo(child1.Id, child1.Id);

            var child2 = new Child2();
            // SIA001 on arg 1: {"Child2","Base"} is missing "Child1"
            Foo(child2.Id, child2.Id);
        }
    }
}
```
<sup><a href='/src/StrongIdAnalyzer.Tests/Samples.cs#L173-L214' title='Snippet source file'>snippet source</a> | <a href='#snippet-InheritanceAbstractClassExplicit' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Abstract class + naming convention only

<!-- snippet: InheritanceAbstractClassConvention -->
<a id='snippet-InheritanceAbstractClassConvention'></a>
```cs
namespace InheritanceAbstractClassConvention
{
    // SIA004 fires because Base/Child1/Child2 also exist in the interface-convention
    // scenario below; in real code this would never happen because there's only one
    // definition per name.
    public abstract class Base
    {
        public abstract Guid Id { get; set; }
    }

    public class Child1 : Base
    {
        public override Guid Id { get; set; }
    }

    public class Child2 : Base
    {
        public override Guid Id { get; set; }
    }

    public static class Usage
    {
        public static void Foo(Guid child1Id, Guid baseId) { }

        public static void Run()
        {
            var child1 = new Child1();
            // OK: override chain gives {"Child1","Base"}
            Foo(child1.Id, child1.Id);

            var child2 = new Child2();
            // SIA001 on arg 1: convention gives {"Child2","Base"}
            Foo(child2.Id, child2.Id);
        }
    }
}
```
<sup><a href='/src/StrongIdAnalyzer.Tests/Samples.cs#L216-L255' title='Snippet source file'>snippet source</a> | <a href='#snippet-InheritanceAbstractClassConvention' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Interface + explicit `[Id]` on every level

<!-- snippet: InheritanceInterfaceExplicit -->
<a id='snippet-InheritanceInterfaceExplicit'></a>
```cs
namespace InheritanceInterfaceExplicit
{
    public interface Base
    {
        [Id<Base>]
        Guid Id { get; set; }
    }

    public class Child1 : Base
    {
        [Id<Child1>]
        public Guid Id { get; set; }
    }

    public class Child2 : Base
    {
        [Id<Child2>]
        public Guid Id { get; set; }
    }

    public static class Usage
    {
        public static void Foo(Guid child1Id, Guid baseId) { }

        public static void Run()
        {
            var child1 = new Child1();
            // OK: interface walk adds "Base" next to "Child1"
            Foo(child1.Id, child1.Id);

            var child2 = new Child2();
            // SIA001 on arg 1: {"Child2","Base"} is missing "Child1"
            Foo(child2.Id, child2.Id);
        }
    }
}
```
<sup><a href='/src/StrongIdAnalyzer.Tests/Samples.cs#L257-L296' title='Snippet source file'>snippet source</a> | <a href='#snippet-InheritanceInterfaceExplicit' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Interface + naming convention only

<!-- snippet: InheritanceInterfaceConvention -->
<a id='snippet-InheritanceInterfaceConvention'></a>
```cs
namespace InheritanceInterfaceConvention
{
    // See the note on InheritanceAbstractClassConvention — same name-collision
    // suppression rationale.
    public interface Base
    {
        Guid Id { get; set; }
    }

    public class Child1 : Base
    {
        public Guid Id { get; set; }
    }

    public class Child2 : Base
    {
        public Guid Id { get; set; }
    }

    public static class Usage
    {
        public static void Foo(Guid child1Id, Guid baseId) { }

        public static void Run()
        {
            var child1 = new Child1();
            // OK: convention tags {"Child1","Base"}
            Foo(child1.Id, child1.Id);

            var child2 = new Child2();
            // SIA001 on arg 1: {"Child2","Base"} is missing "Child1"
            Foo(child2.Id, child2.Id);
        }
    }
}
```
<sup><a href='/src/StrongIdAnalyzer.Tests/Samples.cs#L298-L336' title='Snippet source file'>snippet source</a> | <a href='#snippet-InheritanceInterfaceConvention' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->


## Suppressing namespaces and assemblies

Two `.editorconfig` lists mark types as *not domain types*. A type matched by either list:

 * is never a fix target — SIA002 and SIA003 are suppressed when the untagged side lives there;
 * contributes no convention id at an access site — `graphUser.Id` does not read as `"User"` merely because the receiver is `Microsoft.Graph.Models.User` (see "Inheritance and covariant Id tagging");
 * seeds no [suffix-inference](#suffix-inference-opt-in) ids and is never recognised as a [wrapper type](#wrapper-types-opt-in).

`strongidanalyzer.suppressed_namespaces` matches the containing namespace. Defaults:

 * `System*`
 * `Microsoft*`

`strongidanalyzer.suppressed_assemblies` matches the containing assembly's name. Default: empty. It is the knob for an SDK whose namespaces are not predictable, or one that does not sit under a suppressed root — `Microsoft.Graph` is already covered by `Microsoft*`, a third-party SDK is not:

```editorconfig
[*.cs]
strongidanalyzer.suppressed_assemblies = Auth0*,Stripe.net
```

Both lists share one pattern syntax:

 * Patterns are `.`-segmented. A trailing `*` makes it a prefix match — `System*` matches the `System` namespace itself *and* any `System.<anything>` child namespace, but not unrelated roots like `SystemX`; `Microsoft.Graph*` matches the `Microsoft.Graph` and `Microsoft.Graph.Core` assemblies but not `Microsoft.Graphics`.
 * Without `*`, the pattern is an exact match.
 * A bare `*` matches everything.

Override via `.editorconfig` — a user value fully replaces that list's defaults:

```editorconfig
[*.cs]
strongidanalyzer.suppressed_namespaces = System*,Microsoft*,MyCompany.Logging*
```

Set a value to empty to disable that list (the metadata-target, `object`, and generic-`T` suppressions still apply):

```editorconfig
[*.cs]
strongidanalyzer.suppressed_namespaces =
```

Suppression makes a library member silent; it does not make it *checked*. To have the analyzer hold a library member to a domain, tag it with `[assembly: ExternalId]` below.


## Tagging members of referenced assemblies

Nothing in a referenced assembly can carry `[Id]`, so an SDK's id members are invisible to the analyzer: after suppression `entraUser.Id` is untagged, and assigning it to `_customerId` is not reported. `[assembly: ExternalId]` tags such a member from the consumer's side:

<!-- snippet: ExternalIdSample -->
<a id='snippet-ExternalIdSample'></a>
```cs
// Process.Id is declared in the framework, so nothing can put [Id] on it. The assembly
// attribute tags it from this side: read through Process (or a derived type), Id is a
// "Process" id.
[assembly: ExternalId(typeof(Process), nameof(Process.Id), "Process")]

namespace ExternalIdSample;

public class JobRunner
{
    // id: "Process" (rule 2)
    public int ProcessId { get; set; }

    // id: "Job" (rule 2)
    public int JobId { get; set; }

    public void Track(Process process)
    {
        // OK: "Process" flows to "Process"
        ProcessId = process.Id;

        // SIA001: property 'Process.Id' is [Id("Process")] and flows to property
        // 'JobRunner.JobId', which is [Id("Job")]
        JobId = process.Id;
    }
}
```
<sup><a href='/src/StrongIdAnalyzer.Tests/ExternalIdSamples.cs#L10-L38' title='Snippet source file'>snippet source</a> | <a href='#snippet-ExternalIdSample' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`[assembly: ExternalId(typeof(T), nameof(T.Member), "Domain", ...)]` says: read or written through `T` **or any type derived from it**, `Member` carries those ids. For Microsoft Graph, where `Id` is declared on `Entity` and inherited by `DirectoryObject`, `User`, `Group`, …:

```cs
using Microsoft.Graph.Models;

[assembly: ExternalId(typeof(DirectoryObject), nameof(DirectoryObject.Id), "EntraObject")]
```

Rules:

 * **Properties and fields only.** Parameters and return values of library methods are not covered.
 * **The id is explicit.** It beats everything else — a `[StrongIdIndex]` shipped by the library, an attribute on the member, and every naming convention — and SIA002/SIA003 fixes propose exactly these ids.
 * **The receiver chain is walked, most-derived first, and unioned**, mirroring the naming convention: with mappings for both `User.Id` → `"EntraUser"` and `DirectoryObject.Id` → `"EntraObject"`, `user.Id` is `{"EntraUser","EntraObject"}` and `group.Id` is `{"EntraObject"}`. Several attributes for the same member also union their ids. Interfaces count: a mapping on `IEntity.Id` applies to every implementation.
 * **Mappings travel.** Attributes in referenced assemblies are read too, so a shared project can declare them once for every consumer.
 * **Suppression does not apply.** A mapped member in a suppressed namespace or assembly still carries its ids; that is the point.
 * **Validated at build.** SIA008 (error) fires for a member name the type does not have, or an empty id. Use `nameof` so the compiler checks the name.



## Analyzed sites

Diagnostics fire on:

 * Method, constructor, indexer, and delegate arguments
 * Direct assignments (`=`), including inside object initializers
 * Property and field inline initializers
 * Equality comparisons (`==`, `!=`) — SIA001 when both sides carry different `[Id]` values; SIA002 (with fix) when only one side is tagged and the other is a user-owned untagged member. Comparisons against `Guid.Empty`, literals, locals, and method results stay silent.

Targets declared in referenced metadata (BCL, third-party libraries — e.g. `Dictionary<Guid, T>.this[Guid]`, `Guid.Equals(Guid)`, `object.Equals(object)`) are treated as boundary APIs: SIA003 is suppressed for them because the library author has no way to apply `[Id]`.


## Sources the analyzer can resolve

The source of a value is resolved when it is one of:

 * A property reference (`obj.Prop`)
 * A field reference (`obj._field`)
 * A parameter reference (method argument, lambda parameter, etc.)
 * Any expression whose static type is a recognised wrapper type, when [wrapper types](#wrapper-types-opt-in) are opted in

Other sources are treated as **unknown** and suppress all three diagnostics. This avoids noise on every `Guid.NewGuid()`, every local variable, and every primitive that happens to pass through an expression.

### Literals

No `[Id]` can be attached to a literal, so there is nothing to compare against.

```cs
void Consume([Id<Order>] Guid value) { }

// unknown — literal-like
Consume(Guid.Empty);

// unknown — constructor
Consume(new Guid("00000000-0000-0000-0000-000000000000"));
```

### Local variables

Locals don't support attributes in C#, but the analyzer resolves the initializer expression and propagates a Present id through the local when one is found. A local initialised from a tagged field / property / parameter / return value / element-returning LINQ chain carries that id forward; a local initialised from a literal, an untagged call, or any other expression that resolves to Unknown stays Unknown.

```cs
[Id<Customer>] Guid source = default;

// id flows — copy is Customer
var copy = source;

// SIA001 if Consume expects a non-Customer id
Consume(copy);

var fresh = Guid.NewGuid();

// unknown — initializer resolves to Unknown
Consume(fresh);
```

The initializer only speaks for the local while nothing else writes to it. A local that is later assigned to, incremented, or passed as a `ref` / `out` argument is Unknown on every read — including the reads before the write. Tracking which reads come after which write would mean flow analysis; refusing to guess is the same policy the analyzer applies to every other expression it cannot resolve exactly.

```cs
[Id<Customer>] Guid source = default;

var copy = source;
copy = other;

// unknown — `copy` is written after its declaration
Consume(copy);
```

### Method invocations

Untagged return values stay **unknown** — no noise on `Guid.NewGuid()` and friends. To flow an id through a return value, annotate the method with `[return: Id<T>]` or `[return: UnionId<T1, T2>]` (or their string forms). The id is read from the method's own return attributes, plus any method it overrides or interface member it implements.

```cs
Guid GetOrderId() => Guid.NewGuid();

// unknown — untagged return
Consume(GetOrderId());

// unknown — untagged return
Consume(Guid.NewGuid());

[return: Id<Order>]
Guid LoadOrderId() => Guid.NewGuid();

// OK — id matches
Consume(LoadOrderId());
```

### `await` expressions

The analyzer unwraps `await` to the underlying operation, so `[return: Id]` on an async method flows to the awaited value at the call site.

```cs
Task<Guid> LoadOrderIdAsync() => Task.FromResult(Guid.NewGuid());

// unknown — untagged async return
Consume(await LoadOrderIdAsync());

[return: Id<Order>]
Task<Guid> LoadTaggedOrderIdAsync() => Task.FromResult(Guid.NewGuid());

// OK — id flows through await
Consume(await LoadTaggedOrderIdAsync());
```

### Compound expressions

Conditionals, casts, pattern results, null-coalescing, and any other expression shape collapse to "unknown" — even when every operand would individually resolve.

```cs
[Id<Order>]    Guid a = default;
[Id<Customer>] Guid b = default;

// unknown — ternary
Consume(condition ? a : b);

// unknown — cast chain
Consume((Guid)(object)a);

// unknown — conditional result
Consume(a == Guid.Empty ? b : a);
```


## Collections

An `[Id(...)]` or `[UnionId(...)]` on a collection-typed member describes the elements inside the collection, not the collection itself. The analyzer threads those element ids through LINQ queries, `foreach` loops, and user-defined extensions — so id flow works without attributes on every lambda parameter (which are illegal inside `IQueryable` expression trees anyway, per CS8972).

The collection must be a **single-T enumerable**: an array, or a type that implements exactly one `IEnumerable<T>` construction. That covers `T[]`, `IEnumerable<T>`, `IReadOnlyList<T>`, `List<T>`, `HashSet<T>`, `IQueryable<T>`, and the various immutable/concurrent flavours.

<!-- snippet: TaggedCollectionLinqLambda -->
<a id='snippet-TaggedCollectionLinqLambda'></a>
```cs
public class CustomerList
{
    // [Id] on a single-T collection describes its elements. The tag flows into any
    // site that extracts an element: lambda parameters, foreach variables, .First()
    // results, and through chains of LINQ-shape element-preserving calls.
    [Id<Customer>]
    public IEnumerable<Guid> Ids { get; set; } = [];
}

public class OrderWriter
{
    public void Consume([Id<Order>] Guid value) { }

    public void Go(CustomerList list) =>
        // SIA001 on the argument: `id` inherits "Customer" from list.Ids, which is
        // then passed into a parameter tagged "Order".
        // ReSharper disable once ReturnValueOfPureMethodIsNotUsed
        list.Ids.Select(id => { Consume(id); return id; }).ToList();
}
```
<sup><a href='/src/StrongIdAnalyzer.Tests/Samples.cs#L356-L378' title='Snippet source file'>snippet source</a> | <a href='#snippet-TaggedCollectionLinqLambda' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Only **explicit** `[Id]` / `[UnionId]` attributes on a collection-typed declaration participate in element-id flow. Naming-convention inference (`Id` / `XxxId`) is not applied to collection-typed members — the common case of a `List<Guid>` happening to be named `CustomerIds` would otherwise spuriously acquire an id that no caller can change.


### LINQ

Ids flow through three categories of call, classified by signature rather than by name:

 * **Element-returning** — the following methods on `System.Linq.Enumerable`/`Queryable` surface the receiver's element id as the result's scalar id:
   * `First` / `FirstOrDefault`
   * `Single` / `SingleOrDefault`
   * `Last` / `LastOrDefault`
   * `ElementAt` / `ElementAtOrDefault`
   * `Min`
   * `Max`
   * `Aggregate`

   The `*Async` counterparts from EF Core (`FirstAsync`, `SingleAsync`, …) are recognised by shape: any element-returning name + `Async` whose return type is `Task<T>` / `ValueTask<T>` over the receiver's element type flows the same way, so `await q.Select(_ => _.Tagged).SingleAsync()` is treated as a tagged scalar.
 * **Element-preserving** — the following methods pass the element id through unchanged, so chains like `ids.Where(_ => _ != Guid.Empty).First()` work:
   * `Where`
   * `OrderBy` / `OrderByDescending`
   * `ThenBy` / `ThenByDescending`
   * `Reverse`
   * `Take` / `TakeWhile` / `TakeLast`
   * `Skip` / `SkipWhile` / `SkipLast`
   * `Distinct` / `DistinctBy`
   * `Concat`
   * `Union` / `UnionBy`
   * `Intersect` / `IntersectBy`
   * `Except` / `ExceptBy`
   * `AsEnumerable` / `AsQueryable`
   * `ToArray` / `ToList` / `ToHashSet`
   * `Append` / `Prepend`
 * **`Select` / `SelectMany`** transform the element id according to the selector:
   * Identity lambda `x => x` keeps the receiver's element id.
   * Method group `Select(Converter)` reads `[return: Id(...)]` on the target method.
   * Expression-bodied lambda with a tagged body (`Select(x => GetTagged(x))`) adopts the body's resolved id.
   * `SelectMany(_ => _.TaggedCollection)` takes the id of the **inner collection's** elements. The three-argument overload takes it from the result selector instead, which is the one that decides what the call produces.
   * Any other selector shape drops the id.

A method's own `[return: Id(...)]` always wins over the shape rules above — a helper that maps one domain to another says so on its signature.

The element-preserving shape rule extends to third-party extensions with the same signature (MoreLINQ, custom paging helpers), but only when the element type is one of the method's **own type parameters** — `static IEnumerable<T> Paged<T>(this IEnumerable<T> source, int size)`. A method that names a concrete element type on both sides, `IEnumerable<Guid> → IEnumerable<Guid>`, matches the shape by coincidence and is free to change domain, so it is not assumed to preserve anything.

Lambda parameters in those calls inherit the receiver's element id without an attribute, which is the mechanism that makes `IQueryable` predicates analyzable. Instance methods that take a lambda over their own elements, such as `List<T>.ForEach`, bind the same way as the extension forms. A lambda parameter is never itself a fix site: C# only allows an attribute there inside a parenthesized parameter list, and not at all inside an expression tree, so the id belongs on the collection.


### `foreach`

The loop variable inherits the collection's element id for the body of the loop. Nested `foreach` works the same way — the inner loop sees the inner collection's element id.

<!-- snippet: TaggedCollectionForEach -->
<a id='snippet-TaggedCollectionForEach'></a>
```cs
public class CustomerScan
{
    [Id<Customer>]
    public IEnumerable<Guid> Ids { get; set; } = [];

    public void ConsumeOrder([Id<Order>] Guid value) { }

    public void Go()
    {
        foreach (var id in Ids)
        {
            // SIA001: `id` carries the Customer tag inherited from the collection.
            ConsumeOrder(id);
        }
    }
}
```
<sup><a href='/src/StrongIdAnalyzer.Tests/Samples.cs#L380-L399' title='Snippet source file'>snippet source</a> | <a href='#snippet-TaggedCollectionForEach' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->


### User-defined LINQ-shape extensions

An extension method whose first parameter is `IEnumerable<T>` or `T[]`, and whose return is an `IEnumerable<T>` over the same `T`, is treated as element-preserving by shape. MoreLINQ helpers, EF Core `IQueryable` extensions like `.Include`, and project-local paging helpers all propagate element ids without being on an allowlist.

<!-- snippet: TaggedCollectionUserExtension -->
<a id='snippet-TaggedCollectionUserExtension'></a>
```cs
public static class Paged
{
    // An extension with shape `IEnumerable<T> → IEnumerable<T>` is treated as
    // element-preserving, so element tags flow through it just like through
    // `Where`, `Take`, and `OrderBy`.
    public static IEnumerable<T> TakePage<T>(this IEnumerable<T> source, int page, int size) =>
        source.Skip(page * size).Take(size);
}

public class PagedReader
{
    [Id<Customer>]
    public IEnumerable<Guid> Ids { get; set; } = [];

    [Id<Order>]
    public Guid LatestId { get; set; }

    // SIA001 on the assignment: .First() returns a Customer-tagged Guid after
    // passing through the user-defined element-preserving extension.
    public void Copy() => LatestId = Ids.TakePage(0, 10).First();
}
```
<sup><a href='/src/StrongIdAnalyzer.Tests/Samples.cs#L401-L425' title='Snippet source file'>snippet source</a> | <a href='#snippet-TaggedCollectionUserExtension' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Lambda-parameter binding applies to any extension method on `IEnumerable<T>` regardless of its return type — so `Action<T>` callbacks and void-returning helpers flow ids the same way.

Element-returning inference (`.First()` and friends) stays closed to the `System.Linq.Enumerable`/`Queryable` allowlist — a third-party method named `First` could have different semantics, and the element-returning category depends on the semantics, not the signature.


### Tagging from a generic type parameter

Generic container types — lookup tables, well-known-id registries, per-domain helpers — can declare the Id at the type-parameter level via `[IdTag]`. Collection-typed members of such a container pick up the substituted type argument's short name as an implicit element id at each use site, so LINQ chains and foreach loops bind their element variables to the right id without a per-member attribute.

<!-- snippet: IdTagTypeParameter -->
<a id='snippet-IdTagTypeParameter'></a>
```cs
public class Operation;

public static class WellKnownId<[IdTag] T>
{
    // [IdTag] on the type parameter marks it as an Id source. Members of the
    // containing type implicitly carry the substituted type argument's short name
    // as an Id at every use site — so WellKnownId<Customer>.Guids is treated
    // as a Customer-tagged collection without a per-member attribute.
    public static IEnumerable<Guid> Guids { get; } = [];
}

public class OperationIndex
{
    [Id<Operation>]
    static Guid[] blocked = [];

    [Id<Customer>]
    public Guid LatestCustomerId { get; set; }

    // SIA001: .Except is element-preserving, so the walk terminates at
    // WellKnownId<Operation>.Guids whose implicit tag is "Operation". That tag
    // rides through .First() and collides with the "Customer"-tagged target.
    public void Copy() =>
        LatestCustomerId = WellKnownId<Operation>.Guids.Except(blocked).First();
}
```
<sup><a href='/src/StrongIdAnalyzer.Tests/Samples.cs#L427-L455' title='Snippet source file'>snippet source</a> | <a href='#snippet-IdTagTypeParameter' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The implicit flow is deliberately scoped to collection elements. Scalar members — method returns, properties, parameters — still need explicit `[Id]` / `[UnionId]`; otherwise a factory like `WellKnownId<T>.MakeGuid(int)` would silently id every call site, forcing every receiving field and variable onto the attribute to avoid SIA003. Open-generic references (where the type parameter is still unsubstituted, e.g. member accesses from inside `WellKnownId<T>` itself) produce no implicit id. Multiple `[IdTag]` parameters on the same type contribute a union: a collection declared on `Cross<[IdTag] T1, [IdTag] T2>` carries both id names. Nested types inherit the outer type's `[IdTag]` parameters.


### What is not supported

Multi-type-parameter containers — `Dictionary<K,V>`, `KeyValuePair<K,V>`, `ILookup<K,V>`, `IGrouping<K,T>`, `ValueTuple<…>` — are deliberately excluded in this release. A bare `[Id("Customer")]` attribute on a `Dictionary<Guid,Guid>` has no unambiguous target (key? value? both?), so the analyzer ignores the attribute on these shapes and produces no diagnostics for reads through them.

<!-- snippet: UnsupportedMultiTCollection -->
<a id='snippet-UnsupportedMultiTCollection'></a>
```cs
public class CustomerOrderMap
{
    // [Id] on a Dictionary/KeyValuePair/tuple/grouping carries no element id —
    // the analyzer can't tell whether the id applies to K, V, or both. Flows
    // through these containers stay "unknown" and produce no diagnostics.
    [Id<Customer>]
    public Dictionary<Guid, string> OrdersByCustomer { get; set; } = [];
}
```
<sup><a href='/src/StrongIdAnalyzer.Tests/Samples.cs#L457-L468' title='Snippet source file'>snippet source</a> | <a href='#snippet-UnsupportedMultiTCollection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Distinct attributes for the key and value positions, plus tuple-field-level tagging, are on the roadmap but will require a dedicated design pass.


## Record primary-constructor parameters

When a record is declared with a primary constructor, `[Id(...)]` / `[UnionId(...)]` written on a parameter applies to both the parameter and the auto-generated property. The C# compiler leaves the attribute physically on the parameter (its default target), so reading `record.Member` would otherwise look unattributed. The analyzer bridges this gap: a property synthesized from a primary-constructor parameter inherits the parameter's Id-family attributes for analysis purposes.

<!-- snippet: RecordPrimaryCtorParameter -->
<a id='snippet-RecordPrimaryCtorParameter'></a>
```cs
public record Holder([Id<Order>] Guid Value);

public static class RecordUsage
{
    public static void Consume([Id<Order>] Guid value) { }

    public static void Use(Holder holder) =>
        // no diagnostic — attribute flows to property
        Consume(holder.Value);
}
```
<sup><a href='/src/StrongIdAnalyzer.Tests/Samples.cs#L338-L351' title='Snippet source file'>snippet source</a> | <a href='#snippet-RecordPrimaryCtorParameter' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

An explicit `[property: Id(...)]` on the property still wins — if both targets are attributed, the property's own attribute is used. Naming-convention inference (for properties named `Id` or `XxxId`) is only consulted after both the property's and the parameter's explicit attributes come up empty.

The bridge runs both ways. A `[property: Id(...)]` alone also tags the parameter, so a value passed into the primary constructor is checked against it rather than against the parameter's naming-convention tag:

```cs
public record Holder([property: Id("User")] Guid OwnerId);

// no diagnostic — the parameter carries "User", not the "Owner" its name would infer
new Holder(userId);
```

So write the tag once. Writing it on both targets — `[Id("User")][property: Id("User")]` — is reported as SIA005 on the `[property: ...]` half only: the parameter is the attribute's default target and already covers the property, so that is the half to keep.


## Wrapper types (opt-in)

Many codebases already wrap the primitive in a type instead of tagging it — a hand-rolled `readonly record struct UserId(Guid Value)`, or a generated one from [`StronglyTypedId`](https://github.com/andrewlock/StronglyTypedId), [`StrongTypedId`](https://github.com/steffenskov/StrongTypedId) or [`Vogen`](https://github.com/SteveDunn/Vogen). Out of the box the analyzer never looks at a member's declared type, so a wrapper-typed member is tagged from its *name* like any primitive: `UserId momUserId` and `UserId dadUserId` read as two different ids and assigning one to the other is reported, although the type system already proves both are a `UserId`.

Opt in to have the analyzer treat **a recognised wrapper type as an id**:

```editorconfig
[*.cs]
strongidanalyzer.infer_wrapper_ids = true
```

The key must sit under a section header such as `[*.cs]` — a key placed before the first section of an `.editorconfig` is a global property that Roslyn ignores.

With the flag on, three things carry the wrapper's id:

 * **Anything typed as the wrapper** — properties, fields, parameters, and expressions such as `UserId.New()` or a local of type `UserId`. Naming rules no longer apply to wrapper-typed members, so role prefixes like `momUserId` / `sourceUserId` stop mattering, and `class Order { UserId Id }` reads as a `User` id.
 * **The unwrap** — the member that exposes the primitive (`userId.Value`, `customerId.PrimitiveValue`).
 * **The wrap** — the primitive-typed parameter of the wrapper's constructor, or of a static factory declared on the wrapper (or a base it is built from) that returns it: `new UserId(g)`, `UserId.From(g)`, `CustomerId.Create(g)`.

<!-- snippet: WrapperIds -->
<a id='snippet-WrapperIds'></a>
```cs
// Assumes `strongidanalyzer.infer_wrapper_ids = true` in .editorconfig.
public readonly record struct UserId(Guid Value);

public class Customer
{
    public Guid Id { get; set; }
}

public class Parents
{
    public UserId momUserId;
    public UserId dadUserId;

    // No diagnostic: both fields are UserId, so both carry the "User" id —
    // the role prefixes in their names no longer matter.
    public void Swap() => momUserId = dadUserId;
}

public class Registration
{
    public Guid Raw { get; set; }

    public static void Consume([Id<Order>] Guid value) { }

    public void Use(Customer customer, UserId userId)
    {
        // SIA001: a Customer id is being wrapped as a User id.
        var wrong = new UserId(customer.Id);

        // SIA001: a User id is unwrapped into an Order-tagged parameter.
        Consume(userId.Value);

        // SIA002: an untagged Guid is being wrapped — the fix adds [Id("User")] to Raw.
        var untagged = new UserId(Raw);
    }
}
```
<sup><a href='/src/StrongIdAnalyzer.Tests/Samples.cs#L474-L513' title='Snippet source file'>snippet source</a> | <a href='#snippet-WrapperIds' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Two wrappers flowing into each other never produce a diagnostic — the compiler already enforces that. A wrapper passed *as itself* into a base class, an interface it implements, `object`, or a generic `T` leaks no primitive and is silent too. The diagnostics fire at the seams: SIA001 when a differently-tagged primitive is wrapped or an unwrapped value lands on a differently-tagged target (including through a hand-rolled implicit conversion operator); SIA002 when an untagged primitive is wrapped; SIA003 when an unwrapped value lands on an untagged parameter. Code fixes always target the primitive side — never the wrapper's own `Value` member or constructor parameter.

### What is recognised

A struct or class is a wrapper when its name ends in `Id` (or it carries one of the library markers below) and it exposes exactly one public instance property or field of a primitive shape — a value type or `string`, `bool` excluded so helpers like `IsEmpty` don't get in the way. When several such members exist, the one named `Value` or `PrimitiveValue` is taken. Inherited members count, so the value member may live on a base class. Types in a [suppressed namespace](#suppressing-namespaces) are never recognised.

| Shape | Recognised by | Id |
| --- | --- | --- |
| `readonly record struct UserId(Guid Value)` | name suffix + single value member | `User` |
| `[StronglyTypedId] partial struct CustomerId` (StronglyTypedId) | name suffix; also the `[StronglyTypedId]` attribute in source and the `[GeneratedCode("StronglyTypedId", …)]` stamp in metadata, which admit names without the suffix | `Customer` |
| `class CustomerId : StrongTypedGuid<CustomerId>` (StrongTypedId) | name suffix; also the `IStrongTypedId` marker interface — `PrimitiveValue` on the generic base is the value member, `Create(...)` on the base is a factory | `Customer` |
| `[ValueObject<Guid>] partial struct ProductCode` (Vogen) | the `[ValueObject]` attribute; `From(...)` is a factory | `ProductCode` (whole name when there is no suffix) |
| `readonly record struct Id<T>(Guid Value)` used as `Id<User>`, or `EntityId<User>` | generic wrapper named `Id` / `XxxId` | the type argument's name, `User` |
| `abstract class EntityId { Guid Value }` with `class UserId : EntityId` | both are wrappers; a CRTP base such as `StrongTypedGuid<CustomerId>` takes the id of the wrapper it is parameterised with | `Entity` / `User` |

Not recognised: a non-generic type named exactly `Id` (including a nested `Customer.Id`), `Id<Guid>`-style generics whose only type argument is the primitive itself, types with several primitive members and no `Value` / `PrimitiveValue`, a wrapper whose value member is itself a wrapper, and anything enumerable.

Recognition is structural, so wrappers in a referenced assembly or NuGet package participate with no attribute of any kind — the case where the wrapper types cannot be migrated.

### Interaction with the other rules

 * An explicit `[Id]` / `[UnionId]` still wins. `[Id("Product")] UserId x` is a `Product`, and a `UserId` flowing into it is SIA001; `[Id("User")] UserId x`, `record struct UserId([Id("User")] Guid Value)` and `UserId([Id("User")] Guid value)` are SIA005-redundant. An explicit id on the receiver also wins for the unwrap: `[Id("Payer")] UserId Payer; Take(Payer.Value)` carries `Payer`.
 * Wrapper ids join the known-id set used by [suffix inference](#suffix-inference-opt-in), so `Guid sourceUserId` in a half-migrated codebase resolves to `User` while the `UserId` wrapper still exists.
 * A wrapper-typed `Id` member does not feed SIA004 — its id comes from the type, not from the containing type's name.
 * `record struct CustomerId(Guid Id)` now reads its `Id` member as `Customer`; without the flag rule 1 makes it `CustomerId`.
 * Parameters declared on a wrapper that are not the wrap boundary (`Parse(string input)`, `TryFormat(...)`) are neither tagged nor untagged, so nothing is ever reported against them.
 * Diagnostic messages render a wrapper's id the same way as an explicit one, `[Id("User")]`.


## Keeping the attributes in their own assembly (opt-in)

The generator writes `IdAttribute`, `UnionIdAttribute` and the other attributes into every project as internal types. A project that sees the internals of two such projects, such as a test project with `InternalsVisibleTo` from both, sees two copies of each, and every `[Id]` it writes fails with `CS0433`.

Set this property in each project whose internals other projects see:

```xml
<PropertyGroup>
  <StrongIdAnalyzer_UseEmbeddedAttribute>true</StrongIdAnalyzer_UseEmbeddedAttribute>
</PropertyGroup>
```

The generator then marks every attribute `[Microsoft.CodeAnalysis.Embedded]`, which hides it from other assemblies, `InternalsVisibleTo` included. A project that sees the internals of such a project uses its own copies, so it no longer needs to skip generating them. Tags still cross: the analyzer reads an upstream's `[Id]` by name.

It is off by default because a friend project that does not reference the analyzer can then no longer use an upstream's attributes. Reference the analyzer there too.

With the property set, the generator also writes `Microsoft.CodeAnalysis.EmbeddedAttribute`, as Roslyn's `AddEmbeddedAttributeDefinition()` writes it, so the two merge when another generator adds Roslyn's. It skips its own when the project already declares one, as Polyfill does with `PolyUseEmbeddedAttribute`. On compilers older than Roslyn 4.14 (before the .NET 9.0.300 SDK), the generator's definition also marks itself, which those compilers need. There, a second generator that does the same in the project, such as StringSyntaxAttributeAnalyzer with its own embedded option on, fails with `CS0579`.


## Icon

[Escher Triangle](https://thenounproject.com/icon/escher-triangle-358766/)
