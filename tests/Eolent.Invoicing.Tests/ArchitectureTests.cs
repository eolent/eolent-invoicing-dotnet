using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Eolent.Architecture;

namespace Eolent.Invoicing.Tests;

/// <summary>
/// The architecture rules of Eolent modules (hub ADR 0004 and 0009), applied to this repository with the published Eolent.Architecture package, as an application of your own would:
/// names and folders, layers that point inward, module.json naming every module that is used, no banned package in a layer project, and no banned namespace in the compiled types.
/// </summary>
public sealed class ArchitectureTests
{
    // Eolent.Invoicing.Pdf is not a layer but an optional package of this module (hub ADR 0044) that implements an interface of the Contracts. The rules know no such project, so it is listed with the projects that
    // compose layers; The_pdf_package_uses_the_contracts_only holds it to one reference.
    // Besides the five layers, the module has its load writers (hub spec/load.md): a load program references them, no web host does. They sit on the use cases and no layer references them.
    private static readonly ArchitectureOptions Options = new()
    {
        Prefix = "Eolent",
        HostProjects = ["Eolent.Invoicing.Pdf"],
        Layers = [.. new ArchitectureOptions().Layers, "Load"],
        AllowedWithinModule = new Dictionary<string, string[]>(new ArchitectureOptions().AllowedWithinModule, StringComparer.Ordinal) { ["Load"] = ["Application", "Domain", "Contracts"] },
    };
    private static readonly string Root = ProjectGraph.FindRoot("Eolent.Invoicing.sln");

    // The rule files of the package, copied next to the tests by the project file (EolentLayerRules).
    private static readonly string RulesFolder = Path.Combine(AppContext.BaseDirectory, "layer-rules");

    private static readonly ArchitectureChecks Rules = new(Options);
    private static readonly ProjectGraph Graph = ProjectGraph.Load(Root, Options);

    [Fact]
    public void The_projects_are_named_and_placed_by_the_rules() => Assert.Empty(Rules.Layout(Graph));

    [Fact]
    public void The_layers_point_inward() => Assert.Empty(Rules.References(Graph));

    [Fact]
    public void The_pdf_package_uses_the_contracts_only()
        => Assert.Equal(["Eolent.Invoicing.Contracts"], Graph.Sources.Single(static p => p.Name == "Eolent.Invoicing.Pdf").ProjectReferences);

    [Fact]
    public void The_manifest_names_every_module_that_is_used() => Assert.Empty(Rules.DeclaredDependencies(Graph));

    [Fact]
    public void No_layer_project_references_a_banned_package() => Assert.Empty(Rules.Packages(Graph, RulesFolder));

    [Theory]
    [InlineData("Domain", typeof(Domain.InvoiceStatuses))]
    [InlineData("Contracts", typeof(Contracts.LegacyInvoice))]
    [InlineData("Application", typeof(Application.ICatalogStore))]
    [InlineData("Infrastructure", typeof(Infrastructure.InvoicingModel))]
    [InlineData("Api", typeof(Api.InvoicingModule))]
    public void The_compiled_types_of_a_layer_use_no_banned_namespace(string layer, Type typeOfLayer)
    {
        ArgumentNullException.ThrowIfNull(typeOfLayer);
        var banned = LayerRules.Load(RulesFolder, layer);
        Assert.NotEmpty(banned);
        Assert.Empty(TypeRules.Violations(typeOfLayer.Assembly, banned));
    }

    [Fact]
    public void Every_layer_project_is_in_the_graph()
    {
        var names = Graph.Sources.Select(static p => p.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var layer in Rules.Layers)
        {
            Assert.Contains($"Eolent.Invoicing.{layer}", names);
        }
    }
}
