# Boodskap SDK for C#

Send values to your Space, do what it asks, and call its whole API. .NET 8 or newer, no dependencies.

```
dotnet add package Boodskap
```

```csharp
using Boodskap;
await using var thing = BoodskapClient.Connect("YOUR_SPACE_ADDRESS", "YOUR_THING_TOKEN");
thing.Send(new Dictionary<string, object?> { ["temperature"] = 21.5 });
```

Both values are on your Thing's page, under "Show the code". Every name you send becomes a Signal with its
own live block; there is nothing to set up first.

## What `Send` does for you

- **Keeps a queue.** `Send` returns at once. If the network is away, messages wait (1,000 by default) and
  go out in order when it is back. When more wait than that, the oldest is dropped. `await using` (or
  `Dispose`) delivers what is queued before it closes, and a program that ends without it still gets up to
  ten seconds to deliver.
- **Tries again**, waiting a little longer each time, when the network or the server has a bad moment. A
  message keeps one random key over every try, so it is never counted twice.
- **Stops at a limit.** When your plan's limit is reached it does not keep trying, and says which limit:

```csharp
try
{
    await thing.SendNowAsync(new Dictionary<string, object?> { ["temperature"] = 21.5 });   // waits for the answer
}
catch (LimitException error)
{
    Console.WriteLine($"Limit reached: {error.Meter}, {error.Used} of {error.Limit}");
}
```

`SendNowAsync` goes through the same queue and ends when the API has accepted the message, or throws why it
was not taken: a `LimitException` at a plan limit, a `ProblemException` (with `Status`, `Title`, `Detail`)
when the API refused it, a `BoodskapException` when it was dropped or the client was closed.
`await thing.FlushAsync()` waits until everything queued is delivered; `thing.Pending` says how many wait.
A message can also be text: `thing.Send("temperature=21.5")`.

```csharp
var options = new BoodskapOptions { OnProblem = error => Console.WriteLine("Not sent: " + error.Message) };
await using var thing = BoodskapClient.Connect("YOUR_SPACE_ADDRESS", "YOUR_THING_TOKEN", options);
```

`OnProblem` is told about every message that could not be delivered and every command that was not done.
The other options: `QueueSize` (1000), `Retry` (the first wait, 1 second), `MaxRetry` (60 seconds),
`Timeout` (15 seconds a try), `Thing` (send as this Thing, with an API key).

## Doing what your Space asks

A button, switch or slider on a Board sends your Thing a command: a name, and sometimes a value.

```csharp
thing.OnCommand(async command =>
{
    if (command.Name == "pump") await SetPump((bool)command.Value!);
});
```

When your function ends, the Space is told it was done, and the Board says "Done". If it throws, the Space
is not told, and `OnProblem` hears why. A command sent while your Thing was away arrives when it is back,
for an hour. Each command is done once, in order. `command.Value` is `true` or `false`, a `long`, a
`double`, a `string`, or `null` for a plain press. The library holds a connection open in the background (a
WebSocket), so a command arrives the moment it is sent. While that connection is away it asks every two
seconds instead; `thing.OnCommand(work, every: TimeSpan.FromSeconds(0.5))` asks more often, and
`hold: false` only asks. `await thing.OnCommand(work).StopAsync()` stops listening, and so does closing the
client: when it returns, every command the library took has been run. It needs the Thing's own token.

## The whole API

`Boodskap.Api.ApiClient` has one method for each operation of the API, written from the API's own
description. Make it from a Space address and an API key of that Space:

```csharp
using Boodskap;
using Boodskap.Api;

using var api = new ApiClient("YOUR_SPACE_ADDRESS", "YOUR_API_KEY");
var made = await api.PostV1SpacesKeyThingsAsync(api.SpaceKey!, new Dictionary<string, object?> { ["name"] = "greenhouse" });
var things = await api.GetV1SpacesKeyThingsAsync(api.SpaceKey!, limit: 50);
```

A method is named after its call (`POST /v1/spaces/{key}/things` is `PostV1SpacesKeyThingsAsync`). What goes
in the path comes first, then the body (a dictionary, a list, a `JsonNode` or a `JsonElement`), then what
goes after the `?`, then `idempotencyKey` and `ifMatch` where the API takes them. The answer is a
`JsonElement`. A refusal is a `ProblemException` with `Status`, `Type`, `Title`, `Detail` and `Meter`; at a
plan limit it is a `LimitException`. This client tries nothing twice: pass an `idempotencyKey` when you do.
The stream of live events is not in it.

## Working on it

```
pnpm data:up
pnpm --filter @boodskap/simulator... build
cd sdks/dotnet && dotnet test
```

The tests start the API of this repository on a real port (`apps/simulator/src/sdk-server.ts`) and need
Node and the .NET SDK. They run on the .NET that is installed; the library is built for .NET 8.
`Boodskap/Api/ApiClient.g.cs` is written by `pnpm sdks:generate` (`sdks/tools/generate-dotnet.mjs`); a test
fails when it is out of date.

Apache-2.0.
