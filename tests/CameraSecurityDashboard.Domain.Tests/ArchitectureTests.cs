using System.Xml.Linq;

namespace CameraSecurityDashboard.Domain.Tests;

public sealed class ArchitectureTests
{
    private static readonly string[] ForbiddenAssemblyNames =
    [
        "CameraSecurityDashboard.Infrastructure",
        "CameraSecurityDashboard.Server",
        "CameraSecurityDashboard.Client",
    ];

    [Fact]
    public void DomainCompiledAssemblyDoesNotReferenceForbiddenOuterLayers()
    {
        var domainAssembly = System.Reflection.Assembly.Load("CameraSecurityDashboard.Domain");
        var referencedAssemblies = domainAssembly
            .GetReferencedAssemblies()
            .Select(reference => reference.Name)
            .ToArray();

        Assert.DoesNotContain(referencedAssemblies, name => ForbiddenAssemblyNames.Contains(name, StringComparer.Ordinal));
    }

    [Fact]
    public void DomainProjectHasNoSolutionProjectDependencies()
    {
        var projectPath = FindRepositoryFile("src", "CameraSecurityDashboard.Domain", "CameraSecurityDashboard.Domain.csproj");
        var project = XDocument.Load(projectPath);
        var projectReferences = project.Descendants("ProjectReference").ToArray();

        Assert.Empty(projectReferences);
    }

    private static string FindRepositoryFile(params string[] segments)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine([directory.FullName, .. segments]);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException($"Could not locate repository file: {Path.Combine(segments)}");
    }
}
