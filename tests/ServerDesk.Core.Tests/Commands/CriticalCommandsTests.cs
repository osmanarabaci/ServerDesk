using ServerDesk.Core.Commands;

namespace ServerDesk.Core.Tests.Commands;

public sealed class CriticalCommandsTests
{
    [Theory]
    [InlineData("rm -rf /var/www")]
    [InlineData("rm -r tmp")]
    [InlineData("rm -f -R logs")]
    [InlineData("rm --recursive x")]
    [InlineData("sudo rm -rf /")]
    [InlineData("sudo -u root /bin/rm -fr x")]
    [InlineData("cd /tmp && rm -rf build")]
    [InlineData("ls; reboot")]
    [InlineData("echo $(shutdown -h now)")]
    [InlineData("LANG=C nohup systemctl restart nginx")]
    [InlineData("systemctl --no-block stop postgresql")]
    [InlineData("service nginx restart")]
    [InlineData("kubectl -n payments delete pod api-1")]
    [InlineData("kubectl drain node-3")]
    [InlineData("docker rm -f web")]
    [InlineData("docker system prune -a")]
    [InlineData("docker compose down")]
    [InlineData("mkfs.ext4 /dev/sdb1")]
    [InlineData("dd if=/dev/zero of=/dev/sda bs=1M")]
    [InlineData("psql -c 'DROP TABLE users'")]
    [InlineData("TRUNCATE TABLE orders;")]
    [InlineData("kill -9 1234")]
    [InlineData("killall java")]
    [InlineData("chown -R www-data /")]
    [InlineData("iptables -F")]
    [InlineData("userdel deploy")]
    [InlineData("apt-get -y purge nginx")]
    [InlineData("bash -c 'rm -rf /opt/app'")]
    [InlineData("init 6")]
    [InlineData("journalctl -f | true; halt")]
    public void Check_CriticalCommands_Match(string line) => Assert.NotNull(CriticalCommands.Check(line));

    [Theory]
    [InlineData("ls -la")]
    [InlineData("rm file.txt")]
    [InlineData("rm -f old.log")]
    [InlineData("systemctl status nginx")]
    [InlineData("systemctl restart-is-not-a-verb")]
    [InlineData("kubectl get pods")]
    [InlineData("docker ps")]
    [InlineData("docker logs web")]
    [InlineData("df -h")]
    [InlineData("grep -r reboot /etc")]
    [InlineData("echo shutdown")]
    [InlineData("cat /var/log/reboot.log")]
    [InlineData("kill 1234")]
    [InlineData("chmod 644 file")]
    [InlineData("truncate -s 0 app.log")]
    [InlineData("")]
    public void Check_HarmlessCommands_DoNotMatch(string line) => Assert.Null(CriticalCommands.Check(line));

    [Fact]
    public void Check_ReportsRuleAndSegment()
    {
        var match = CriticalCommands.Check("uptime && sudo systemctl restart nginx");

        Assert.NotNull(match);
        Assert.Equal("Servis durdurma / yeniden başlatma", match.Rule);
        Assert.Equal("systemctl restart nginx", match.Segment);
    }

    [Theory]
    [InlineData("npm run deploy*", "npm run deploy:prod", true)]
    [InlineData("npm run deploy*", "cd app && npm   run deploy", true)]
    [InlineData("npm run deploy*", "npm run test", false)]
    [InlineData("helm uninstall", "HELM uninstall api", true)]
    [InlineData("helm uninstall", "echo helm uninstall", false)]
    [InlineData("a.b", "axb", false)]
    public void Check_UserPatterns_AreCaseInsensitivePrefixGlobs(string pattern, string line, bool expected) =>
        Assert.Equal(expected, CriticalCommands.Check(line, [pattern]) is not null);

    [Fact]
    public void Check_NestedWildcards_DoNotBacktrack()
    {
        // A backtracking match would run into the match timeout, which counts as critical (not null).
        // No clock here: building the rules the first time takes over a second on a slow CI machine.
        Assert.Null(CriticalCommands.Check(new string('a', 20_000), ["a*a*a*a*a*a*a*b"]));
    }

    [Theory]
    [InlineData("*", false)]
    [InlineData("  ", false)]
    [InlineData("helm *", true)]
    public void IsValidPattern(string pattern, bool expected) => Assert.Equal(expected, CriticalCommands.IsValidPattern(pattern));
}
