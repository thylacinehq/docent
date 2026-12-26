using System.Runtime.InteropServices;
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

// A client, service manager or closed SSH session that stops the server: finish and record what is running.
// Only for the commands that run until stopped; a `check` cut short must not exit as if it had passed.
var registrations = new List<PosixSignalRegistration>();
if (args is ["serve" or "dashboard", ..])
    foreach (var signal in new[] { PosixSignal.SIGTERM, PosixSignal.SIGHUP })
        registrations.Add(PosixSignalRegistration.Create(signal, context =>
        {
            context.Cancel = true;
            stop.Cancel();
        }));

try
{
    return await Cli.RunAsync(
        args, Wiring.Create,
        new CliContext(Console.In, stdout, stderr, Environment.GetEnvironmentVariable),
        stop.Token);
}
finally
{
    // Used here, so they live as long as the command: a collected registration stops handling its signal.
    foreach (var registration in registrations) registration.Dispose();
}
