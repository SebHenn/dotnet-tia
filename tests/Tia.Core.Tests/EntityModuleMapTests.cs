using Tia.Core.Configuration;

namespace Tia.Core.Tests;

public sealed class EntityModuleMapTests : IDisposable
{
    private readonly string _root;

    public EntityModuleMapTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "tia-entity-map-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // A leaked temp tree on a locked file is not worth failing the run over.
        }
    }

    private string Write(params string[] segments)
    {
        var path = Path.Combine([_root, .. segments]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, string.Empty);
        return path;
    }

    // --- Load ---

    [Fact]
    public void Load_reads_entries_and_drops_empty_scopes()
    {
        var path = Write("map.json");
        File.WriteAllText(path, """
            {
              "src/Models/Orders/Order.cs": ["Quirco.Orders.Tests", ""],
              "src/Models/Users/User.cs": []
            }
            """);

        var map = EntityModuleMap.Load(path, out var error);

        Assert.Null(error);
        Assert.NotNull(map);
        Assert.Equal(1, map.EntryCount);
        Assert.Equal(["Quirco.Orders.Tests"], map.ScopeFor(["src/Models/Orders/Order.cs"])!.OrderBy(p => p, StringComparer.Ordinal));
    }

    [Fact]
    public void Load_normalizes_backslashes_in_keys()
    {
        var path = Write("map.json");
        File.WriteAllText(path, """{ "src\\Models\\Orders\\Order.cs": ["Quirco.Orders.Tests"] }""");

        var map = EntityModuleMap.Load(path, out _);

        Assert.NotNull(map!.ScopeFor(["src/Models/Orders/Order.cs"]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Load_reports_why_it_returned_null(bool malformed)
    {
        var path = Write("map.json");
        File.WriteAllText(path, malformed ? """{ "a": ["b"] """ : "absent");

        var map = EntityModuleMap.Load(path, out var error);

        Assert.Null(map);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    // --- ScopeFor ---

    [Fact]
    public void ScopeFor_unions_scopes_of_mapped_files()
    {
        var map = EntityModuleMap.FromEntries(
        [
            new("a.cs", new HashSet<string>(["One.Tests"], StringComparer.Ordinal)),
            new("b.cs", new HashSet<string>(["Two.Tests"], StringComparer.Ordinal)),
        ]);

        var scope = map.ScopeFor(["a.cs", "b.cs"])!;

        Assert.Equal(2, scope.Count);
        Assert.Contains("One.Tests", scope);
        Assert.Contains("Two.Tests", scope);
    }

    [Fact]
    public void ScopeFor_any_unmapped_file_means_no_filter()
    {
        var map = EntityModuleMap.FromEntries([new("a.cs", new HashSet<string>(["One.Tests"], StringComparer.Ordinal))]);

        Assert.Null(map.ScopeFor(["a.cs", "unmapped.cs"]));
        Assert.Null(map.ScopeFor([]));
    }

    [Fact]
    public void ScopeFor_is_case_sensitive_on_paths()
    {
        var map = EntityModuleMap.FromEntries([new("src/Models/Orders/Order.cs", new HashSet<string>(["One.Tests"], StringComparer.Ordinal))]);

        Assert.Null(map.ScopeFor(["src/Models/orders/Order.cs"]));
    }

    // --- Builder ---

    [Fact]
    public void Build_maps_core_entities_and_configurations_by_domain_convention()
    {
        Write("src", "Quirco.Cvs.DataAccess", "Models", "Orders", "Order.cs");
        File.WriteAllText(Path.Combine(_root, "src", "Quirco.Cvs.DataAccess", "Models", "Orders", "Order.cs"),
            "namespace Quirco.Cvs.DataAccess.Models.Orders;\npublic class Order : Entity;\n");
        Write("src", "Quirco.Cvs.DataAccess", "Configuration", "Orders", "OrderConfiguration.cs");
        File.WriteAllText(Path.Combine(_root, "src", "Quirco.Cvs.DataAccess", "Configuration", "Orders", "OrderConfiguration.cs"),
            "sealed class OrderConfiguration : IEntityTypeConfiguration<Quirco.Cvs.DataAccess.Models.Orders.Order>;\n");
        Write("src", "modules", "orders", "Quirco.Orders.Tests", "Quirco.Orders.Tests.csproj");

        var (map, stats) = EntityModuleMapBuilder.Build(_root);

        Assert.Equal(["Quirco.Orders.Tests"], map.ScopeFor(["src/Quirco.Cvs.DataAccess/Models/Orders/Order.cs"])!);
        Assert.Equal(["Quirco.Orders.Tests"], map.ScopeFor(["src/Quirco.Cvs.DataAccess/Configuration/Orders/OrderConfiguration.cs"])!);
        Assert.Equal(1, stats.Modules);
        Assert.Equal(1, stats.EntityFilesMapped);
        Assert.Equal(1, stats.ConfigFilesMapped);
        Assert.Equal(0, stats.UnmappedConfigFiles);
    }

    [Fact]
    public void Build_names_scope_by_project_file_not_directory()
    {
        Write("src", "Quirco.Cvs.DataAccess", "Models", "Orders", "Order.cs");
        File.WriteAllText(Path.Combine(_root, "src", "Quirco.Cvs.DataAccess", "Models", "Orders", "Order.cs"),
            "namespace Quirco.Cvs.DataAccess.Models.Orders;\npublic class Order;\n");
        // The directory and the assembly name can drift apart; selection matches the assembly.
        Write("src", "modules", "orders", "Quirco.Orders.Tests", "Quirco.Order.Tests.csproj");

        var (map, _) = EntityModuleMapBuilder.Build(_root);

        Assert.Equal(["Quirco.Order.Tests"], map.ScopeFor(["src/Quirco.Cvs.DataAccess/Models/Orders/Order.cs"])!);
    }

    [Fact]
    public void Build_matches_domain_to_module_slug_case_insensitively()
    {
        Write("src", "Quirco.Cvs.DataAccess", "Models", "Orders", "Order.cs");
        File.WriteAllText(Path.Combine(_root, "src", "Quirco.Cvs.DataAccess", "Models", "Orders", "Order.cs"),
            "namespace Quirco.Cvs.DataAccess.Models.Orders;\npublic class Order;\n");
        Write("src", "modules", "orders", "Quirco.Orders.Tests", "Quirco.Orders.Tests.csproj");

        var (map, _) = EntityModuleMapBuilder.Build(_root);

        Assert.NotNull(map.ScopeFor(["src/Quirco.Cvs.DataAccess/Models/Orders/Order.cs"]));
    }

    [Fact]
    public void Build_leaves_domain_without_module_unmapped()
    {
        Write("src", "Quirco.Cvs.DataAccess", "Models", "Users", "User.cs");
        File.WriteAllText(Path.Combine(_root, "src", "Quirco.Cvs.DataAccess", "Models", "Users", "User.cs"),
            "namespace Quirco.Cvs.DataAccess.Models.Users;\npublic class User;\n");
        Write("src", "Quirco.Cvs.DataAccess", "Configuration", "Users", "UserConfiguration.cs");
        File.WriteAllText(Path.Combine(_root, "src", "Quirco.Cvs.DataAccess", "Configuration", "Users", "UserConfiguration.cs"),
            "sealed class UserConfiguration : IEntityTypeConfiguration<User>;\n");

        var (map, stats) = EntityModuleMapBuilder.Build(_root);

        Assert.Equal(0, map.EntryCount);
        Assert.Equal(1, stats.UnmappedConfigFiles);
        Assert.Contains("src/Quirco.Cvs.DataAccess/Configuration/Users/UserConfiguration.cs", stats.UnmappedConfigSamples);
    }

    [Fact]
    public void Build_maps_module_owned_entities_and_skips_testless_modules()
    {
        Write("src", "modules", "limits", "Quirco.Limits.Domain", "Entities", "Limit.cs");
        File.WriteAllText(Path.Combine(_root, "src", "modules", "limits", "Quirco.Limits.Domain", "Entities", "Limit.cs"),
            "namespace Quirco.Limits.Domain.Entities;\npublic class Limit;\n");
        // Same module, not an entity namespace: must stay unmapped.
        Write("src", "modules", "limits", "Quirco.Limits.Application", "CreateLimit.cs");
        File.WriteAllText(Path.Combine(_root, "src", "modules", "limits", "Quirco.Limits.Application", "CreateLimit.cs"),
            "namespace Quirco.Limits.Application.Handlers;\npublic class CreateLimitHandler;\n");
        Write("src", "modules", "limits", "Quirco.Limits.Tests", "Quirco.Limits.Tests.csproj");
        // A module with entities but no test project: empty scope, so nothing maps.
        Write("src", "modules", "settings", "Quirco.Settings.Domain", "Entities", "Setting.cs");
        File.WriteAllText(Path.Combine(_root, "src", "modules", "settings", "Quirco.Settings.Domain", "Entities", "Setting.cs"),
            "namespace Quirco.Settings.Domain.Entities;\npublic class Setting;\n");

        var (map, stats) = EntityModuleMapBuilder.Build(_root);

        Assert.Equal(["Quirco.Limits.Tests"],
            map.ScopeFor(["src/modules/limits/Quirco.Limits.Domain/Entities/Limit.cs"])!);
        Assert.Equal(1, map.EntryCount);
        Assert.Equal(1, stats.Modules);
    }

    [Fact]
    public void Build_skips_generated_output_directories()
    {
        Write("src", "Quirco.Cvs.DataAccess", "obj", "Debug", "Order.cs");
        File.WriteAllText(Path.Combine(_root, "src", "Quirco.Cvs.DataAccess", "obj", "Debug", "Order.cs"),
            "namespace Quirco.Cvs.DataAccess.Models.Orders;\npublic class Order;\n");
        Write("src", "modules", "orders", "Quirco.Orders.Tests", "Quirco.Orders.Tests.csproj");

        var (map, _) = EntityModuleMapBuilder.Build(_root);

        Assert.Equal(0, map.EntryCount);
    }

    [Fact]
    public void ToJson_round_trips_through_load_sorted_and_stable()
    {
        var map = EntityModuleMap.FromEntries(
        [
            new("b.cs", new HashSet<string>(["Z.Tests", "A.Tests"], StringComparer.Ordinal)),
            new("a.cs", new HashSet<string>(["One.Tests"], StringComparer.Ordinal)),
        ]);
        var json = map.ToJson();

        Assert.True(json.IndexOf("\"a.cs\"", StringComparison.Ordinal) < json.IndexOf("\"b.cs\"", StringComparison.Ordinal));

        var path = Write("roundtrip.json");
        File.WriteAllText(path, json);
        var reread = EntityModuleMap.Load(path, out _);

        Assert.NotNull(reread);
        Assert.Equal(map.EntryCount, reread.EntryCount);
        Assert.Equal(["A.Tests", "Z.Tests"], reread.ScopeFor(["b.cs"])!.OrderBy(p => p, StringComparer.Ordinal));
        Assert.Equal(json, reread.ToJson());
    }
}
