// Harmless dummy process simulating FACEIT Anti-Cheat (faceit) presence for black-box anti-cheat tests.
// Automatically terminates if stdin closes or after 20 seconds safety timeout.
var readySignal = args.Length > 0 ? args[0] : null;
if (!string.IsNullOrWhiteSpace(readySignal))
{
    File.WriteAllText(readySignal, Environment.ProcessId.ToString());
}

using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
var tcs = new TaskCompletionSource();
_ = Task.Run(() =>
{
    try { while (Console.In.Read() != -1) { } } catch { }
    tcs.TrySetResult();
});
cts.Token.Register(() => tcs.TrySetResult());
await tcs.Task;
