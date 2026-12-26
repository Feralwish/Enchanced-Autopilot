using System.Security.Cryptography;
using Mono.Cecil;
using Mono.Cecil.Cil;

// Generate compiler-only metadata from the local game. No changes to the game
// or to the runtime binding paths. Never put these files in a mod package.
if (args.Length != 3 || args[2] is not ("Client" or "Server"))
    throw new ArgumentException("Expected game directory, API version and side.");
string game = Path.GetFullPath(args[0]);
string output = Path.GetFullPath("../../../../obj/refs-"+args[2], AppContext.BaseDirectory);
string buildRoot = Path.GetFullPath(Path.Combine(output,"..",".."));
if (Path.GetFileName(buildRoot) != "build" ||
    !File.Exists(Path.Combine(buildRoot, "EnhancedAutopilot.csproj")) ||
    !File.Exists(Path.Combine(buildRoot, "References", "References.csproj")))
    throw new InvalidOperationException("Run the reference tool from the project build directory.");
Directory.CreateDirectory(output);
foreach (string name in new[] { "BarotraumaCore", args[2]=="Client"?"Barotrauma":"DedicatedServer" })
{
    string source = Path.Combine(game, name + ".dll");
    string destination = Path.Combine(output, name + ".dll");
    string stamp = destination + ".sha256";
    string Hash(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }
    var identity = System.Reflection.AssemblyName.GetAssemblyName(source);
    if (identity.Name != name || identity.Version != Version.Parse(name == "BarotraumaCore" ? "1.0.0.0" : args[1]))
        throw new InvalidOperationException("Unexpected version of " + source);
    string fingerprint = Hash(source) + " " + Hash(typeof(Program).Assembly.Location);
    if (File.Exists(stamp) && File.Exists(destination) &&
        File.ReadAllText(stamp) == fingerprint + " " + Hash(destination)) continue;
    using var resolver = new DefaultAssemblyResolver();
    resolver.AddSearchDirectory(game);
    using var assembly = AssemblyDefinition.ReadAssembly(source, new ReaderParameters { AssemblyResolver=resolver });
    var module = assembly.MainModule;
    module.Resources.Clear();
    foreach (var type in module.GetTypes())
    {
        if (type.Name == "<Module>") continue;
        if (type.IsNested) type.IsNestedPublic=true;
        else type.IsPublic=true;
        foreach (var field in type.Fields)
            if (!type.Events.Any(e => e.Name == field.Name)) field.IsPublic=true;
        foreach (var method in type.Methods)
        {
            if (!method.IsRuntimeSpecialName || !method.IsStatic) method.IsPublic=true;
            if (!method.HasBody) continue;
            method.Body = new MethodBody(method);
            var il = method.Body.GetILProcessor();
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Throw);
        }
    }
    var attribute = typeof(System.Runtime.CompilerServices.ReferenceAssemblyAttribute).GetConstructor(Type.EmptyTypes)!;
    assembly.CustomAttributes.Add(new CustomAttribute(module.ImportReference(attribute)));
    assembly.Write(destination + ".new");
    File.Move(destination + ".new",destination,true);
    File.WriteAllText(stamp,fingerprint + " " + Hash(destination));
    Console.WriteLine($"Generated {name} compiler metadata for {assembly.Name.Version}.");
}
