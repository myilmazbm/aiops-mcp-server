using System.Management.Automation.Language;

namespace AiOps.Mcp.Tests;

/// <summary>One hashtable is splatted into the preflight and the installer, and it is kept for the next upgrade.</summary>
public class InstallerParameterTests
{
    [Theory]
    [InlineData("deploy/Install-AiOpsMcp.ps1")]
    [InlineData("deploy/Test-AiOpsPrerequisites.ps1")]
    public void The_list_of_alert_senders_still_answers_to_its_earlier_name(string script)
    {
        var ast = Parser.ParseFile(RepoFile(script), out _, out var errors);
        Assert.Empty(errors);

        var parameter = Assert.Single(ast.ParamBlock.Parameters, p => p.Name.VariablePath.UserPath == "AlertSourceIps");
        var alias = Assert.Single(parameter.Attributes.OfType<AttributeAst>(), a => a.TypeName.Name == "Alias");
        Assert.Equal("ScomSourceIps", Assert.IsType<StringConstantExpressionAst>(Assert.Single(alias.PositionalArguments)).Value);
    }

    [Fact]
    public void The_installer_asks_only_for_parameters_it_has()
    {
        // $PSBoundParameters holds the real name, never the alias: a misspelt or outdated name
        // there loses the setting on every upgrade, without an error.
        var ast = Parser.ParseFile(RepoFile("deploy/Install-AiOpsMcp.ps1"), out _, out _);
        var parameters = ast.ParamBlock.Parameters.Select(p => p.Name.VariablePath.UserPath);

        var asked = ast.FindAll(a => a is InvokeMemberExpressionAst { Member: StringConstantExpressionAst { Value: "ContainsKey" } } call
                && call.Expression.Extent.Text == "$PSBoundParameters", searchNestedScriptBlocks: true)
            .Select(a => ((StringConstantExpressionAst)((InvokeMemberExpressionAst)a).Arguments[0]).Value).ToList();

        Assert.Contains("AlertSourceIps", asked);
        Assert.Subset(parameters.ToHashSet(), asked.ToHashSet());
    }

    private static string RepoFile(string relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, relativePath)))
            dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? throw new FileNotFoundException(relativePath), relativePath);
    }
}
