using Dispatch.Host;

await using WebApplication app = EngineHost.Create(args);
await app.RunAsync();
