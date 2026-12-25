using System.Text;
using Docent.Server;

var utf8 = new UTF8Encoding(false);
var stdout = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true };
var stderr = new StreamWriter(Console.OpenStandardError(), utf8) { AutoFlush = true };

// In serve mode stdout carries only the protocol, which opens the raw stream itself.
// Anything else in the process that writes to the console lands on stderr.
Console.SetOut(stderr);

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };

return await Cli.RunAsync(
    args, Wiring.Create(),
    new CliContext(Console.In, stdout, stderr, Environment.GetEnvironmentVariable),
    stop.Token);
