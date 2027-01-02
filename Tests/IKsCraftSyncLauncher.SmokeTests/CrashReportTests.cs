using System.Text.Json;
using IKsCraftSyncLauncher.Models;
using IKsCraftSyncLauncher.Services;

internal static class CrashReportTests
{
    static void Check(bool condition,string reason){ if(!condition) throw new Exception(reason); }
    internal static async Task Capture()
    {
        var temp=Directory.CreateTempSubdirectory("CraftSyncCrash-");
        try
        {
            var root=temp.FullName;
            var now=DateTime.UtcNow;
            Check((await CrashReports.LatestAsync(root,now)).Contains("ありません"),"missing latest");
            var file=Path.Combine(temp.CreateSubdirectory("logs").FullName,"latest.log");
            File.WriteAllText(file,"old launch");
            File.SetLastWriteTimeUtc(file,now.AddHours(-1));
            Check(!(await CrashReports.LatestAsync(root,now)).Contains("old launch"),"stale latest");
            using(var locked=new FileStream(file,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
                Check((await CrashReports.LatestAsync(root,now.AddHours(-2))).Contains("読み取れません"),"locked latest");
            File.WriteAllText(file,"old\n"+new string('英',900000)+"\nlast line\n");
            string tail=await CrashReports.LatestAsync(root,now);
            Check(tail.Contains("last line")&&!tail.Contains("old"),"tail");
            var p=new ClientReportPayload {ReportType="Crash",Log="FIRST\n"+new string('漢',600000)+"\nLAST",
                LatestLog=new string('界',800000)+"\n[CHAT] private\n--username Alex --accessToken secret\njava.lang.OutOfMemoryError: Java heap space"};
            byte[] serialized=CrashReports.Serialize(p);
            var actual=JsonSerializer.Deserialize<ClientReportPayload>(serialized)!;
            Check(serialized.Length<=CrashReports.MaxBytes && actual.Log.StartsWith("FIRST") && actual.Log.EndsWith("LAST"),"json size");
            Check(!actual.LatestLog.Contains("private") && !actual.LatestLog.Contains("secret") && actual.LatestLog.Contains("Alex"),"mask");
            CrashReports.Analyze(actual,root);
            Check(actual.Cause.Contains("メモリ") && actual.Advice.Contains("latest.log"),"latest diagnosis");
            var legacy=new ClientReportPayload{Log="java.lang.UnsupportedClassVersionError: test"};
            CrashReports.Analyze(legacy,root);
            Check(legacy.Cause.Contains("Java") && CrashReports.Logs(legacy).Contains("添付なし"),"legacy diagnosis");
            var unknown=new ClientReportPayload{Log="unknown failure",Cause="invalid"};
            CrashReports.Analyze(unknown,root);
            Check(unknown.Cause.Contains("特定できません"),"unknown");
        }
        finally {temp.Delete(true);}
    }
    internal static async Task Send(HostServer server,string url,string root)
    {
        var received=new TaskCompletionSource<ClientReportPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.ClientReportReceived+=(_,e)=>{
            if(e.ReportType=="Crash")received.TrySetResult(JsonSerializer.Deserialize<ClientReportPayload>(e.ReportJson)!);
        };
        var start=DateTime.UtcNow;
        string path=Path.Combine(Directory.CreateDirectory(Path.Combine(root,"logs")).FullName,"latest.log");
        File.WriteAllText(path,"[CHAT] private\npassword=secret\nMod ID: 'irons_lib', Requested by: 'irons_spellbooks', Expected range: '[1,2)', Actual version: '[MISSING]'");
        var p=new ClientReportPayload{ReportType="Crash",Log="Mod loading failed",ClientId="smoke-client",ClientName="SMOKE-PC",
            PackName="SmokePack",LatestLog=await CrashReports.LatestAsync(root,start)};
        var receipt=await new ClientReportService().SendAsync(url,p);
        var actual=await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(receipt.ReportType=="Crash" && actual.Cause.Contains("irons_lib") && actual.Advice.Contains("前提MOD"),"host analysis");
        Check(!actual.LatestLog.Contains("secret") && !actual.LatestLog.Contains("private") && actual.Log==p.Log,"host received logs");
        var saved=JsonSerializer.Deserialize<ClientReportPayload>(File.ReadAllText(Directory.GetFiles(server.ReportsDirectory,"*-"+receipt.ReportId+".json").Single()))!;
        Check(saved.Cause==actual.Cause && saved.LatestLog==actual.LatestLog,"persistent diagnostic");
    }
}
