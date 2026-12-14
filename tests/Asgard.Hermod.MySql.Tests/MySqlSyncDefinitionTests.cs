using Xunit;

namespace Asgard.Hermod.MySql.Tests;

/// <summary>验证完整结构签名、可执行 DDL 边界与目录可见性。</summary>
public sealed class MySqlSyncDefinitionTests
{
    private const string Options = "ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci";

    [Fact]
    public void ParsesEscapedNamesAndLiteralsAndExcludesVolatileCounter()
    {
        const string body = "`id` int NOT NULL AUTO_INCREMENT, `part` int NOT NULL, `a``b` varchar(56) DEFAULT 'a,b' COMMENT 'it''s (ok)', PRIMARY KEY (`id`,`part`), KEY `ix` (`a``b`)";
        var table = Parse(body, "ENGINE=InnoDB AUTO_INCREMENT=42 DEFAULT CHARSET=utf8mb4");
        var other = Parse(body);
        Assert.Equal(other.Signature, table.Signature);
        Assert.Equal(other.CreateDefinition, table.CreateDefinition);
        Assert.Equal(["id", "part"], table.PrimaryKey);
        Assert.True(table.CanSyncRows);
        Assert.False(table.Columns[0].CanAdd);
        Assert.False(table.Columns[1].CanAdd);
        Assert.True(table.Columns[2].CanAdd);
        Assert.Equal("a`b", table.Columns[2].Name);
        Assert.Contains(Options, table.CreateDefinition);
        Assert.DoesNotContain("AUTO_INCREMENT=42", table.CreateDefinition);
    }

    [Theory]
    [InlineData("`id` int NOT NULL, `computed` int GENERATED ALWAYS AS ((`id` + 1)) STORED, PRIMARY KEY (`id`)")]
    [InlineData("`id` int NOT NULL, CONSTRAINT `fk` FOREIGN KEY (`id`) REFERENCES `other` (`id`), PRIMARY KEY (`id`)")]
    [InlineData("`id` int NOT NULL, PRIMARY KEY (`id`), CONSTRAINT `ck` CHECK ((`id` > 0))")]
    [InlineData("`id` int NOT NULL, `x` text COMMENT 'ok'; SELECT 1, PRIMARY KEY (`id`)")]
    public void ComplexDefinitionsRequireReview(string body)
    {
        var table = Parse(body);
        Assert.Null(table.CreateDefinition);
        Assert.False(table.CanSyncRows);
        Assert.All(table.Columns, column => Assert.False(column.CanAdd));
    }

    [Fact]
    public void TriggerVisibilityAndDefinitionsAffectSignatureAndWriteEligibility()
    {
        const string body = "`id` int NOT NULL, PRIMARY KEY (`id`)";
        var plain = Parse(body);
        var hidden = Parse(body, visible: false);
        var triggered = Parse(body, triggers: [["audit", "AFTER", "INSERT"]]);
        Assert.True(plain.CanSyncRows);
        Assert.False(hidden.CanSyncRows);
        Assert.Null(hidden.CreateDefinition);
        Assert.False(triggered.CanSyncRows);
        Assert.Null(triggered.CreateDefinition);
        Assert.NotEqual(plain.Signature, hidden.Signature);
        Assert.NotEqual(plain.Signature, triggered.Signature);
    }

    [Theory]
    [InlineData("varchar(80)", false)]
    [InlineData("varchar(80) COLLATE utf8mb4_bin", false)]
    [InlineData("varchar(80) COLLATE utf8mb4_0900_bin", true)]
    [InlineData("binary(16)", true)]
    public void OnlyOrdinalKeyComparisonsEnableAutomaticRowWrites(string keyType, bool supported)
    {
        var table = Parse($"`id` {keyType} NOT NULL, PRIMARY KEY (`id`)");
        Assert.Equal(supported, table.CanSyncRows);
        Assert.NotNull(table.CreateDefinition);
    }

    [Theory]
    [InlineData("`amount` decimal(65,2)")]
    [InlineData("`stamp` timestamp DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP")]
    public void NonRoundtrippableColumnsStillAllowSchemaCreation(string input)
    {
        var table = Parse($"`id` int NOT NULL, {input}, PRIMARY KEY (`id`)");
        Assert.False(table.CanSyncRows);
        Assert.NotNull(table.CreateDefinition);
    }

    private static Asgard.Hermod.Abstractions.Models.DatabaseSyncTable Parse(string body, string options = Options,
        bool visible = true, IReadOnlyList<string[]>? triggers = null) =>
        MySqlSyncDefinition.Parse("table", $"CREATE TABLE `table` ({body}) {options}", "utf8mb4_0900_ai_ci", visible, triggers ?? []);
}
