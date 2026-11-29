using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using YARG.RemoteLibrary;
class MonoProbe
{
    static async Task Main(string[] args)
    {
        var root = Path.GetFullPath(args[0]); var node = args[1];
        var echo = Path.Combine(root, "echo.cjs");
        File.WriteAllText(echo, "let s='';process.stdin.on('data',x=>s+=x);process.stdin.on('end',()=>console.log(s.trim()));");
        var output = await WorkerProcess.Run(node, new[] { echo }, root, "Unicode λ with quotes \" and space", null, CancellationToken.None, 10);
        if (output.Trim() != "Unicode λ with quotes \" and space") throw new Exception("Mono worker pipe mismatch.");
        Console.WriteLine("PASS Unity-bundled Mono launches the actual worker host and preserves UTF-8 input/output.");
        var hang = Path.Combine(root, "hang.cjs"); var marker = Path.Combine(root, "orphan-marker");
        if (File.Exists(marker)) File.Delete(marker);
        File.WriteAllText(hang, "require('child_process').spawn(process.execPath,['-e',`setTimeout(()=>require('fs').writeFileSync(process.argv[1],'orphan'),2000)`,process.argv[2]],{stdio:'ignore'});console.log('ready');setInterval(()=>{},1000);");
        var ready = new TaskCompletionSource<bool>(); using var cancel = new CancellationTokenSource();
        var task = WorkerProcess.Run(node, new[] { hang, marker }, root, null, line => ready.TrySetResult(true), cancel.Token, 10);
        if (await Task.WhenAny(ready.Task, Task.Delay(3000)) != ready.Task) throw new Exception("Mono did not deliver worker progress while running.");
        cancel.Cancel();
        try { await task; throw new Exception("Worker ignored cancellation."); } catch (OperationCanceledException) { }
        await Task.Delay(2500);
        if (File.Exists(marker)) throw new Exception("Worker child survived cancellation.");
        Console.WriteLine("PASS Unity-bundled Mono streams progress and cancels the entire Linux worker group.");
    }
}
