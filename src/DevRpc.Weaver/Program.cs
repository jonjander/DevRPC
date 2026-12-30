using DevRpc.Weaver;

// Invoked by DevRpc.targets after CoreCompile:
//   dotnet DevRpc.Weaver.dll --assembly obj/.../App.dll --references obj/.../devrpc.refs.txt [--keyfile key.snk] [--delaysign]
// Messages use the canonical MSBuild format so warnings/errors show up in the IDE.

string? assembly = null, references = null, keyFile = null;
bool delaySign = false, publicSign = false, verbose = false;
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--assembly": assembly = args[++i]; break;
        case "--references": references = args[++i]; break;
        case "--keyfile": keyFile = args[++i]; break;
        case "--delaysign": delaySign = true; break;
        case "--publicsign": publicSign = true; break;
        case "--verbose": verbose = true; break;
        default:
            Console.WriteLine($"DevRpc.Weaver : error DRW901: unknown argument '{args[i]}'");
            return 2;
    }
}
if (assembly == null || references == null)
{
    Console.WriteLine("DevRpc.Weaver : error DRW901: usage: --assembly <path> --references <file> [--keyfile <snk>] [--delaysign]");
    return 2;
}

try
{
    var weaver = new ModuleWeaver(assembly, File.ReadAllLines(references).Where(l => l.Trim().Length > 0).ToList(), keyFile, delaySign, publicSign, verbose);
    return weaver.Run();
}
catch (Exception ex)
{
    Console.WriteLine($"{assembly} : error DRW900: DevRpc weaving failed: {ex.GetType().Name}: {ex.Message.ReplaceLineEndings(" ")} " +
                      "(the assembly was left unchanged; set <DevRpcWeave>false</DevRpcWeave> to build without weaving)");
    Console.WriteLine(ex.ToString());
    return 1;
}
