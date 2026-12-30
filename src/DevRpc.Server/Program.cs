using DevRpc.Server;

try
{
    var app = ServerApp.Build(args);
    app.Run();
    return 0;
}
catch (Microsoft.Extensions.Options.OptionsValidationException ex)
{
    Console.Error.WriteLine("DevRpc server configuration error: " + ex.Message);
    return 1;
}
catch (InvalidOperationException ex) when (ex.Message.StartsWith("DevRpc:", StringComparison.Ordinal))
{
    Console.Error.WriteLine("DevRpc server configuration error: " + ex.Message);
    return 1;
}
