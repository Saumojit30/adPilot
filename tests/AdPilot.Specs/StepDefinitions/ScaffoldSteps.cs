using Reqnroll;

namespace AdPilot.Specs.StepDefinitions;

[Binding]
public sealed class ScaffoldSteps
{
    private string _repoRoot = string.Empty;

    [Given("the AdPilot repository")]
    public void GivenTheRepository()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "adpilot.sln")))
        {
            dir = dir.Parent;
        }

        _repoRoot = dir?.FullName ?? throw new InvalidOperationException("adpilot.sln not found.");
    }

    [Then("the docs folder contains {string}")]
    public void ThenDocsContains(string fileName)
    {
        var path = Path.Combine(_repoRoot, "docs", fileName);
        if (!File.Exists(path))
        {
            throw new InvalidOperationException($"Expected docs/{fileName} to exist.");
        }
    }
}
