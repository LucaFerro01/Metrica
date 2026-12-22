using System.Xml.Linq;
using Metrica.TestInfrastructure;

namespace Metrica.TrainingPlan.Core.Tests;

/// <summary>
/// Il dominio del piano non dipende da infrastruttura (DEC-005): l'unico riferimento di progetto e' la libreria delle formule, nessun
/// pacchetto, e nell'assembly compilato nessun riferimento oltre alla libreria di base di .NET e alle formule.
/// </summary>
public sealed class CoreDependencyTests
{
    private const string FormulasAssemblyName = "Metrica.Analytics.Formulas";

    private static readonly string ProjectFile = Path.Combine(
        RepositoryRoot.Path, "src", "services", "training-plan", "src", "Metrica.TrainingPlan.Core", "Metrica.TrainingPlan.Core.csproj");

    [Fact]
    public void Csproj_ReferencesOnlyTheFormulasProject_AndNoPackages()
    {
        var project = XDocument.Load(ProjectFile);

        var references = project.Descendants()
            .Where(e => e.Name.LocalName is "ProjectReference" or "PackageReference" or "FrameworkReference" or "Reference" or "COMReference" or "Import")
            .Select(e => e.Name.LocalName + " " + (e.Attribute("Include") ?? e.Attribute("Project"))?.Value)
            .ToList();

        var reference = Assert.Single(references);
        Assert.StartsWith("ProjectReference ", reference);
        Assert.EndsWith("Metrica.Analytics.Formulas.csproj", reference);
        Assert.Equal("Microsoft.NET.Sdk", project.Root!.Attribute("Sdk")?.Value);   // niente SDK Web: nessun riferimento implicito ad ASP.NET
    }

    [Fact]
    public void Assembly_ReferencesOnlyTheBaseClassLibraryAndTheFormulas()
    {
        var assembly = typeof(CoreAssembly).Assembly;

        var references = assembly.GetReferencedAssemblies().Select(a => a.Name!).ToList();

        Assert.Equal("Metrica.TrainingPlan.Core", assembly.GetName().Name);
        Assert.NotEmpty(references);
        Assert.All(references, name => Assert.True(
            name == FormulasAssemblyName || name == "System.Runtime" || name.StartsWith("System.", StringComparison.Ordinal),
            $"Riferimento non ammesso nel dominio del piano: {name}"));
    }
}
