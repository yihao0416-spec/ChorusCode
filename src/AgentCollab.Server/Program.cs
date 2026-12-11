using AgentCollab.Server;

var port = Environment.GetEnvironmentVariable("CHORUSCODE_PORT")
    ?? Environment.GetEnvironmentVariable("AGENTCOLLAB_PORT")
    ?? "5188";

var effectiveArgs = args.Length == 0 ? ["--urls", $"http://127.0.0.1:{port}"] : args;
var app = ServerHost.CreateWebApplication(effectiveArgs, contentRootPath: AppContext.BaseDirectory);
await ServerHost.InitializeAsync(app);
app.Run();
