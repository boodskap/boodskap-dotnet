// SPDX-License-Identifier: Apache-2.0
// Sends one reading every five seconds. Run it unchanged:
//
//     BOODSKAP_SPACE=<your Space address> BOODSKAP_TOKEN=<your Thing's token> dotnet run
//
using Boodskap;

var space = Environment.GetEnvironmentVariable("BOODSKAP_SPACE") ?? throw new InvalidOperationException("Set BOODSKAP_SPACE to your Space address.");
var token = Environment.GetEnvironmentVariable("BOODSKAP_TOKEN") ?? throw new InvalidOperationException("Set BOODSKAP_TOKEN to your Thing's token.");
var options = new BoodskapOptions { OnProblem = error => Console.WriteLine("Not sent: " + error.Message) };

await using var thing = BoodskapClient.Connect(space, token, options);
thing.OnCommand(command => Console.WriteLine("asked: " + command));

while (true)
{
    var temperature = Math.Round(20 + Random.Shared.NextDouble() * 5, 1);
    thing.Send(new Dictionary<string, object?> { ["temperature"] = temperature });
    Console.WriteLine("queued " + temperature.ToString(System.Globalization.CultureInfo.InvariantCulture));
    if (args.Contains("--once")) break;
    await Task.Delay(TimeSpan.FromSeconds(5));
}
await thing.FlushAsync();
