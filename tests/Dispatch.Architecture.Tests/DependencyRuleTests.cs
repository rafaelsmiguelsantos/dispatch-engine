using System.Reflection;
using System.Xml.Linq;
using Dispatch.Domain;
using Xunit;

namespace Dispatch.Architecture.Tests;

/// <summary>
/// Reads the project files instead of the compiled assemblies: the compiler drops references
/// nobody uses yet, so a forbidden one would stay invisible until its first use.
/// </summary>
public sealed class DependencyRuleTests
{
    private const string Domain = "Dispatch.Domain";
    private const string Application = "Dispatch.Application";
    private const string Host = "Dispatch.Host";
    private const string Simulator = "Dispatch.Simulator";
    private const string AdapterPrefix = "Dispatch.Adapters.";

    public static TheoryData<string> SourceProjects => new(Projects.Keys);

    private static readonly Dictionary<string, XDocument> Projects = LoadProjects();

    [Theory]
    [MemberData(nameof(SourceProjects))]
    public void Project_references_point_inwards(string project)
    {
        IEnumerable<string> forbidden = References(project, "ProjectReference")
            .Select(path => Path.GetFileNameWithoutExtension(path.Replace('\\', '/')))
            .Where(target => !IsAllowed(project, target));

        Assert.Empty(forbidden);
    }

    [Fact]
    public void Domain_has_no_package_or_framework_reference()
    {
        Assert.Empty(References(Domain, "PackageReference"));
        Assert.Empty(References(Domain, "FrameworkReference"));
        Assert.All(
            typeof(CostMatrix).Assembly.GetReferencedAssemblies(),
            reference => Assert.StartsWith("System.", reference.Name, StringComparison.Ordinal));
    }

    [Fact]
    public void Host_knows_every_adapter()
    {
        string[] adapters = [.. Projects.Keys.Where(name => name.StartsWith(AdapterPrefix, StringComparison.Ordinal))];
        string[] hosted = [.. References(Host, "ProjectReference").Select(path => Path.GetFileNameWithoutExtension(path.Replace('\\', '/')))];

        Assert.NotEmpty(adapters);
        Assert.Subset(hosted.ToHashSet(), adapters.ToHashSet());
    }

    private static bool IsAllowed(string from, string to) => from switch
    {
        Domain => false,
        Application => to == Domain,
        Host => to is Domain or Application || to.StartsWith(AdapterPrefix, StringComparison.Ordinal),

        // The second composition root: it runs the real engine, but with nothing that needs a server.
        Simulator => to is Domain or Application or AdapterPrefix + "InMemory" or AdapterPrefix + "TravelTime" or AdapterPrefix + "JsonLines",
        _ => to is Domain or Application, // adapters
    };

    private static IEnumerable<string> References(string project, string kind) =>
        Projects[project].Descendants(kind).Select(element => element.Attribute("Include")!.Value);

    private static Dictionary<string, XDocument> LoadProjects()
    {
        // Written by the project file, so the test works wherever the binaries are placed.
        string source = typeof(DependencyRuleTests).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(attribute => attribute.Key == "SourceDirectory").Value!;

        return Directory
            .EnumerateFiles(source, "*.csproj", SearchOption.AllDirectories)
            .ToDictionary(path => Path.GetFileNameWithoutExtension(path), path => XDocument.Load(path));
    }
}
