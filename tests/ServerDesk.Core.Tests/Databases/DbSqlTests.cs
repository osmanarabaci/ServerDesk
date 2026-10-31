using ServerDesk.Core.Databases;
using ServerDesk.Core.Inventory;

namespace ServerDesk.Core.Tests.Databases;

public sealed class DbSqlTests
{
    [Theory]
    [InlineData("""{"database":"app"}""", "app")]
    [InlineData("""{"database":""}""", null)]
    [InlineData("not json", null)]
    [InlineData(null, null)]
    public void DatabaseName_FromEndpointOptions(string? options, string? expected) =>
        Assert.Equal(expected, DbSql.DatabaseName(new ServerEndpoint(Guid.NewGuid(), EndpointProtocol.PostgreSql, 5432, null, options)));

    [Theory]
    [InlineData(DbEngine.SqlServer, "a]b", "[a]]b]")]
    [InlineData(DbEngine.PostgreSql, "a\"b", "\"a\"\"b\"")]
    [InlineData(DbEngine.MySql, "a`b", "`a``b`")]
    public void Quote_EscapesClosingCharacter(DbEngine engine, string name, string expected) => Assert.Equal(expected, DbSql.Quote(engine, name));

    [Fact]
    public void SelectTop_PerEngine()
    {
        var table = new DbObject("dbo", "Müşteri", false);
        Assert.Equal("SELECT TOP (100) * FROM [dbo].[Müşteri];", DbSql.SelectTop(DbEngine.SqlServer, table));
        Assert.Equal("SELECT * FROM \"dbo\".\"Müşteri\" LIMIT 100;", DbSql.SelectTop(DbEngine.PostgreSql, table));
    }
}
