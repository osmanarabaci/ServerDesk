using ServerDesk.Core.Inventory;

namespace ServerDesk.Core.Tests.Inventory;

public sealed class ServerImportTests
{
    [Fact]
    public void SshConfig_ConcreteHosts_WithHostNamePortUser()
    {
        const string config = """
            # personal
            Host *
                ServerAliveInterval 30
                User everyone

            Host prd-web-01 web1
                HostName 10.0.1.10
                Port 2222
                User deploy
                IdentityFile ~/.ssh/id_ed25519

            Host stg-db
              hostname=db.stg.local
              user = postgres

            Host *.internal !bastion jump
                HostName bastion.example.com

            Match host foo
                User nobody

            Include ~/.ssh/config.d/*
            Host bad-port
                Port 70000
            """;
        var result = SshConfigParser.Parse(config);

        Assert.Equal(["prd-web-01", "web1", "stg-db", "jump", "bad-port"], result.Candidates.Select(c => c.Name));
        var web = result.Candidates[0];
        Assert.Equal(("10.0.1.10", "deploy", ServerEnvironment.Production), (web.Host, web.User, web.Environment));
        Assert.Equal([(EndpointProtocol.Ssh, 2222)], web.Endpoints);
        Assert.Equal(6, web.Line);
        Assert.Equal("10.0.1.10", result.Candidates[1].Host); // same block
        var db = result.Candidates[2];
        Assert.Equal(("db.stg.local", "postgres", ServerEnvironment.Staging, 22), (db.Host, db.User, db.Environment, db.Endpoints[0].Port));
        Assert.Equal("bastion.example.com", result.Candidates[3].Host); // the patterns are skipped, the alias is kept
        Assert.Null(result.Candidates[3].User); // "Host *" defaults are not applied
        Assert.Equal(22, result.Candidates[4].Endpoints[0].Port);
        Assert.Contains(result.Problems, p => p.Message.StartsWith("Include", StringComparison.Ordinal));
        Assert.Contains(result.Problems, p => p.Message == "Geçersiz port: 70000");
    }

    [Theory]
    [InlineData("prd-web-01", ServerEnvironment.Production)]
    [InlineData("web.prod.local", ServerEnvironment.Production)]
    [InlineData("STG_DB", ServerEnvironment.Staging)]
    [InlineData("api-dev", ServerEnvironment.Development)]
    [InlineData("qa-runner", ServerEnvironment.Test)]
    [InlineData("product-api", ServerEnvironment.Unspecified)]
    public void GuessEnvironment_FromSeparateNameParts(string name, ServerEnvironment expected) =>
        Assert.Equal(expected, ImportNames.GuessEnvironment(name));

    [Fact]
    public void Csv_Template_ParsesWithoutProblems()
    {
        var result = ServerCsv.Parse(ServerCsv.Template);
        Assert.Empty(result.Problems);
        Assert.Equal(2, result.Candidates.Count);
        var sql = result.Candidates[1];
        Assert.Equal(["Müşteri A", "Test"], sql.GroupPath);
        Assert.Equal(ServerOs.Windows, sql.Os);
        Assert.Equal([(EndpointProtocol.Rdp, 3389), (EndpointProtocol.Mssql, 1433)], sql.Endpoints);
    }

    [Fact]
    public void Csv_QuotesBomOrderAndProblems()
    {
        const string text = "﻿Host,Name,Notes,Environment\r\n" +
                            "10.0.0.1,\"web, eski\",\"satır 1\nsatır 2 \"\"tırnak\"\"\",\r\n" +
                            ",eksik-host,,\n" +
                            "10.0.0.3,x,,uzay\n" +
                            "\n" +
                            "10.0.0.4,prd-api,,\n";
        var result = ServerCsv.Parse(text);

        Assert.Equal(["web, eski", "prd-api"], result.Candidates.Select(c => c.Name));
        Assert.Equal("satır 1\nsatır 2 \"tırnak\"", result.Candidates[0].Notes);
        Assert.Equal([(EndpointProtocol.Ssh, 22)], result.Candidates[0].Endpoints); // no port column: SSH 22
        Assert.Equal(ServerEnvironment.Production, result.Candidates[1].Environment); // guessed from the name
        Assert.Equal([(4, "Ad ve host gerekli."), (5, "Bilinmeyen ortam: uzay")], result.Problems.Select(p => (p.Line, p.Message)));
    }

    [Fact]
    public void Csv_WithoutNameOrHost_IsRefused() =>
        Assert.Equal("Başlık satırında en az 'name' ve 'host' sütunları olmalı.", Assert.Single(ServerCsv.Parse("ad,ip\nx,y").Problems).Message);

    [Fact]
    public void Csv_WriteThenParse_RoundTrips_AndGuardsFormulas()
    {
        var group = Guid.NewGuid();
        var tag = Guid.NewGuid();
        var now = DateTimeOffset.Now;
        Server[] servers =
        [
            new(Guid.NewGuid(), "=HYPERLINK(\"x\")", "10.0.0.1", ServerEnvironment.Staging, ServerOs.Windows, group, false, "not, \"alıntı\"", [tag],
                [new ServerEndpoint(Guid.NewGuid(), EndpointProtocol.Rdp, 3390, Guid.NewGuid(), null), new ServerEndpoint(Guid.NewGuid(), EndpointProtocol.MySql, 3306, null, null)],
                now, now),
        ];
        var csv = ServerCsv.Write(servers, id => id == group ? ["Müşteri A", "Prod"] : [], id => id == tag ? "kritik" : null);

        Assert.Contains("\"'=HYPERLINK(\"\"x\"\")\"", csv, StringComparison.Ordinal);
        Assert.DoesNotContain(servers[0].Endpoints[0].CredentialId!.Value.ToString(), csv, StringComparison.Ordinal);
        var back = Assert.Single(ServerCsv.Parse(csv).Candidates);
        Assert.Equal("=HYPERLINK(\"x\")", back.Name);
        Assert.Equal(["Müşteri A", "Prod"], back.GroupPath);
        Assert.Equal(["kritik"], back.Tags);
        Assert.Equal([(EndpointProtocol.Rdp, 3390), (EndpointProtocol.MySql, 3306)], back.Endpoints);
        Assert.Equal((ServerEnvironment.Staging, ServerOs.Windows, "not, \"alıntı\""), (back.Environment, back.Os, back.Notes));
    }
}
