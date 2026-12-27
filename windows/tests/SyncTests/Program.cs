using System.Diagnostics;
using System.Reflection;

namespace SakerBrowser.SyncTests;

// Marks a check. `Slow` ones derive keys, wait for real timers or start a server.
[AttributeUsage(AttributeTargets.Method)] internal sealed class TestAttribute : Attribute;

internal static class Check
{
    internal static void That(bool condition,string what){if(!condition)throw new InvalidOperationException(what);}
    internal static void Equal<T>(T actual,T expected,string what){if(!EqualityComparer<T>.Default.Equals(actual,expected))throw new InvalidOperationException($"{what}: got {actual}, expected {expected}");}
    internal static void Same<T>(IEnumerable<T> actual,IEnumerable<T> expected,string what)
    {
        var a=actual.ToArray();var e=expected.ToArray();
        if(!a.SequenceEqual(e))throw new InvalidOperationException($"{what}: got [{string.Join(", ",a)}], expected [{string.Join(", ",e)}]");
    }
    internal static async Task<SyncException> Fails(SyncError error,Func<Task> action,string what)
    {
        try{await action();}catch(SyncException failure){Equal(failure.Error,error,what);return failure;}
        throw new InvalidOperationException(what+": nothing failed");
    }
}

internal static class Program
{
    // `dotnet run -- [part of a name] [--server path/to/saker-sync]`
    private static async Task<int> Main(string[] arguments)
    {
        int server=Array.IndexOf(arguments,"--server");
        if(server>=0&&server+1<arguments.Length){RealServer.Binary=Path.GetFullPath(arguments[server+1]);arguments=[..arguments[..server],..arguments[(server+2)..]];}
        string filter=arguments.FirstOrDefault()??"";int passed=0,failed=0;
        // Failures here are expected and checked; the log shows only with --log.
        if(arguments.Contains("--log"))SyncLog.Writer=Console.WriteLine;
        foreach(var test in Assembly.GetExecutingAssembly().GetTypes().OrderBy(t=>t.Name).SelectMany(t=>t.GetMethods(BindingFlags.Static|BindingFlags.NonPublic|BindingFlags.Public)).Where(m=>m.GetCustomAttribute<TestAttribute>()!=null)){
            string name=test.DeclaringType!.Name+"."+test.Name;
            if(!filter.StartsWith("--",StringComparison.Ordinal)&&!name.Contains(filter,StringComparison.OrdinalIgnoreCase))continue;
            if(test.DeclaringType==typeof(ServerTests)&&RealServer.Binary==null){Console.WriteLine($"skip  {name} (needs --server)");continue;}
            var watch=Stopwatch.StartNew();
            try{
                if(test.Invoke(null,null) is Task task)await task.WaitAsync(TimeSpan.FromMinutes(3));
                passed++;Console.WriteLine($"ok    {name} ({watch.ElapsedMilliseconds} ms)");
            }catch(Exception error){
                failed++;Console.WriteLine($"FAIL  {name}: {(error is TargetInvocationException{InnerException:{} inner}?inner:error)}");
            }
        }
        Console.WriteLine($"{passed} passed, {failed} failed");
        return failed==0&&passed>0?0:1;
    }
}
