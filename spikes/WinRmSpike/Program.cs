// Usage: dotnet run --project spikes/WinRmSpike -- <host> <DOMAIN\user | user>
// The password is read from the terminal without echo and is never written anywhere.
using System.Net;
using System.Text;
using ServerDesk.Core.Health;
using WinRmSpike;

if (args.Length < 2)
{
    Console.Error.WriteLine("Kullanım: dotnet run --project spikes/WinRmSpike -- <host> <DOMAIN\\kullanıcı>");
    return 2;
}

var host = args[0];
var (domain, user) = args[1].Contains('\\') ? (args[1][..args[1].IndexOf('\\')], args[1][(args[1].IndexOf('\\') + 1)..]) : ("", args[1]);
Console.Write($"{args[1]} parolası: ");
var password = ReadSecret();
Console.WriteLine();

try
{
    using var client = new WinRmClient(host, 5985, new NetworkCredential(user, password, domain));
    var started = DateTime.UtcNow;
    var (exitCode, stdout, stderr) = await client.RunAsync("powershell", HealthScripts.Windows["powershell ".Length..], CancellationToken.None);
    Console.WriteLine($"Çıkış kodu: {exitCode} · {(DateTime.UtcNow - started).TotalMilliseconds:0} ms");
    if (stderr.Length > 0) Console.WriteLine("stderr: " + Shorten(stderr));
    Console.WriteLine("stdout: " + Shorten(stdout));
    var reading = HealthScripts.ParseWindows(stdout);
    Console.WriteLine(reading is null
        ? "SONUÇ: çıktı ayrıştırılamadı"
        : $"SONUÇ: CPU %{reading.Cpu:0} · RAM %{reading.Memory:0} · Disk {reading.DiskMount} %{reading.Disk:0} · uptime {reading.Uptime}");
    return reading is null ? 1 : 0;
}
catch (Exception ex)
{
    Console.WriteLine($"HATA: {ex.GetType().Name}: {ex.Message}");
    for (var inner = ex.InnerException; inner is not null; inner = inner.InnerException) Console.WriteLine($"  ← {inner.GetType().Name}: {inner.Message}");
    return 1;
}

static string ReadSecret()
{
    var text = new StringBuilder();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter) return text.ToString();
        if (key.Key == ConsoleKey.Backspace) { if (text.Length > 0) text.Length--; continue; }
        if (!char.IsControl(key.KeyChar)) text.Append(key.KeyChar);
    }
}

static string Shorten(string text) => text.Length > 400 ? text[..400] + "…" : text;
