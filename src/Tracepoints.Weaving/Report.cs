namespace Tracepoints;

public static class Report
{
    public static void Print(BindResult bind, TextWriter log)
    {
        foreach (var r in bind.Reports)
        {
            string tag = r.Status switch { Status.Ok => "ok   ", Status.Warning => "warn ", _ => "ERROR" };
            string sites = r.IsContext ? "" : $" -> {r.Sites} site(s)";
            log.WriteLine($"  {tag} {(r.IsContext ? "context " : "")}{r.Name}: {r.Description}{sites}");
            foreach (var m in r.Messages) log.WriteLine($"         {m}");
        }
    }
}
