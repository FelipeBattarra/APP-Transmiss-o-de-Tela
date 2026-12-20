using System.Text.RegularExpressions;

namespace Transmissao.Tests;

/// <summary>
/// O WPF só descobre chaves de recurso repetidas ao abrir o app (e fecha na hora).
/// Este teste pega isso antes, em qualquer SO.
/// </summary>
public class XamlTests
{
    [Fact]
    public void No_duplicate_resource_keys_in_any_xaml()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "src", "Transmissao.App"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var appDir = Path.Combine(dir!.FullName, "src", "Transmissao.App");
        var files = Directory.GetFiles(appDir, "*.xaml", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .ToList();
        Assert.NotEmpty(files);

        // Chaves do App (dicionários mesclados) + de cada janela, por arquivo.
        var problems = new List<string>();
        foreach (var f in files)
        {
            var dupes = Regex.Matches(File.ReadAllText(f), "x:Key=\"([^\"]+)\"")
                .GroupBy(m => m.Groups[1].Value).Where(g => g.Count() > 1).Select(g => g.Key);
            problems.AddRange(dupes.Select(k => $"{Path.GetFileName(f)}: {k}"));
        }
        Assert.True(problems.Count == 0, "Chaves repetidas: " + string.Join(", ", problems));
    }
}
