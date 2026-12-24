using AiOps.Mcp.Inventory;
using AiOps.Mcp.Tools.Linux;

namespace AiOps.Mcp.Tests;

/// <summary>What can be checked without a SQL Server; the lab tests execute the statements.</summary>
public class InventorySchemaTests
{
    private static readonly string[] Scripts = typeof(InventoryDatabase).Assembly.GetManifestResourceNames()
        .Where(n => n.Contains(".Db.Scripts.", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();

    private static string Read(string name)
    {
        using var reader = new StreamReader(typeof(InventoryDatabase).Assembly.GetManifestResourceStream(name)!);
        return reader.ReadToEnd();
    }

    [Fact]
    public void Migrations_run_in_the_order_of_their_numbers()
        => Assert.Equal(["0001_server_inventory.sql", "0002_linux_inventory.sql", "0003_server_inventory_notes.sql"], Scripts.Select(s => s[(s.IndexOf(".Scripts.", StringComparison.Ordinal) + 9)..]));

    [Fact]
    public void The_linux_table_is_created_once_with_the_collation_of_the_database()
    {
        var statements = Read(Scripts[1]).Split('\n').Where(l => !l.StartsWith("--", StringComparison.Ordinal)).ToList();

        Assert.StartsWith("IF NOT EXISTS", statements[0], StringComparison.Ordinal);
        Assert.DoesNotContain(statements, l => l.Contains("COLLATE", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void No_script_has_a_character_that_DbUp_replaces()
        // It takes $name$ for a variable and fails for a name it does not know.
        => Assert.All(Scripts, s => Assert.DoesNotContain(Read(s), c => c == '$'));

    [Fact]
    public void Every_section_of_a_windows_server_is_stored_and_read()
    {
        Assert.Matches(@"ADD Notes varchar\(max\) NULL", Read(Scripts[2]));
        foreach (var column in InventoryCollector.AllSections.Append("notes"))
        {
            Assert.Matches($@"(?i)\b{column}\s+= (ISNULL\(@{column},\s+target\.{column}\)|@{column})", SqlInventoryRepository.UpsertSql);
            Assert.Contains($", @{column}", SqlInventoryRepository.UpsertSql, StringComparison.OrdinalIgnoreCase);
        }

        // The reader takes the sections by position.
        var selected = SqlInventoryRepository.FindSql.Split('\n')[0]["SELECT ".Length..].Trim().Split(", ");
        Assert.Equal(["servername", "collectedatutc", "notes", .. InventoryCollector.AllSections], selected.Select(c => c.ToLowerInvariant()));
    }

    [Fact]
    public void Every_section_is_a_column_of_the_table_and_of_the_statements()
    {
        var table = Read(Scripts[1]).Split('\n').Where(l => l.Contains("varchar(max)", StringComparison.Ordinal))
            .Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0]).ToList();

        Assert.Equal([.. LinuxInventoryParser.Sections, "notes"], table.Select(c => c.ToLowerInvariant()));
        foreach (var column in table)
        {
            Assert.Matches($@"\b{column}\s+= @{column.ToLowerInvariant()}\b", SqlLinuxInventoryRepository.UpsertSql);
            Assert.Contains($", @{column.ToLowerInvariant()}", SqlLinuxInventoryRepository.UpsertSql, StringComparison.Ordinal);
        }

        // The reader takes the sections by position.
        var selected = SqlLinuxInventoryRepository.FindSql.Split('\n')[0]["SELECT ".Length..].Trim().Split(", ");
        Assert.Equal(["ServerName", "CollectedAtUtc", "Notes"], selected[..3]);
        Assert.Equal(LinuxInventoryParser.Sections, selected[3..].Select(c => c.ToLowerInvariant()));
    }
}
