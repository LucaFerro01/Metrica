using System.Xml.Linq;
using Metrica.TestInfrastructure;

namespace Metrica.Analytics.Formulas.Tests;

/// <summary>
/// La purezza delle formule e' garantita dai riferimenti del progetto, non da una convenzione (DEC-008, REQ-019): nessun
/// riferimento a progetti o pacchetti, e nell'assembly compilato nessun riferimento oltre alla libreria di base di .NET.
/// </summary>
public sealed class FormulasPurityTests
{
    private static readonly string ProjectFile = Path.Combine(
        RepositoryRoot.Path, "src", "services", "analytics", "src", "Metrica.Analytics.Formulas", "Metrica.Analytics.Formulas.csproj");

    [Fact]
    public void Csproj_HasNoProjectOrPackageReferences()
    {
        var project = XDocument.Load(ProjectFile);

        var references = project.Descendants()
            .Where(e => e.Name.LocalName is "ProjectReference" or "PackageReference" or "FrameworkReference" or "Reference" or "COMReference" or "Import")
            .Select(e => e.Name.LocalName + " " + (e.Attribute("Include") ?? e.Attribute("Project"))?.Value)
            .ToList();

        Assert.Empty(references);
        Assert.Equal("Microsoft.NET.Sdk", project.Root!.Attribute("Sdk")?.Value);   // niente SDK Web: nessun riferimento implicito ad ASP.NET
    }

    [Fact]
    public void Assembly_ReferencesOnlyTheBaseClassLibrary()
    {
        var assembly = typeof(FormulasAssembly).Assembly;

        var references = assembly.GetReferencedAssemblies().Select(a => a.Name!).ToList();

        Assert.Equal("Metrica.Analytics.Formulas", assembly.GetName().Name);
        Assert.NotEmpty(references);
        Assert.All(references, name => Assert.True(
            name == "System.Runtime" || name.StartsWith("System.", StringComparison.Ordinal),
            $"Riferimento non ammesso nelle formule: {name}"));
    }
}
