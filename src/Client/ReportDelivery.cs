using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace EnhancedAutopilot;

// This is a public address baked into the client build. Neither the game server nor
// save data can redirect a report. No account credentials belong in the client.
internal static class ReportDelivery
{
    internal const int LimitBytes=48000;
    internal static readonly Uri? Endpoint=ParseEndpoint(typeof(ReportDelivery).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a=>a.Key=="EAReportEndpoint")?.Value);

    internal static Uri? ParseEndpoint(string? address)=>
        Uri.TryCreate(address,UriKind.Absolute,out var uri) && uri.Scheme=="https" && uri.IsDefaultPort &&
        uri.Host.EndsWith(".workers.dev",StringComparison.OrdinalIgnoreCase) && uri.AbsolutePath=="/reports" &&
        uri.UserInfo.Length==0 && uri.Query.Length==0 && uri.Fragment.Length==0 ? uri : null;

    internal enum Outcome { Created, TooLarge, Busy, Unconfirmed }
    internal readonly record struct Result(Outcome Status,int Number=0);

    internal static string TitleName(string? raw)
    {
        if(string.IsNullOrWhiteSpace(raw))return "";
        var name=new StringBuilder();
        bool visible=false;
        foreach(var rune in raw.EnumerateRunes())
        {
            if(name.Length+rune.Utf16SequenceLength>32)break;
            if(Rune.IsLetter(rune) || Rune.IsDigit(rune))visible=true;
            else if(rune.Value is not (' ' or '_' or '-') && Rune.GetUnicodeCategory(rune) is not
                    (System.Globalization.UnicodeCategory.NonSpacingMark or
                     System.Globalization.UnicodeCategory.SpacingCombiningMark or
                     System.Globalization.UnicodeCategory.EnclosingMark))continue;
            name.Append(rune);
        }
        return visible?name.ToString().Trim():"";
    }

    private static CancellationTokenSource? inFlight;
    // An approved request survives closing its preview, but must not keep an
    // unloaded assembly and its delegates in memory for the entire HTTP timeout.
    internal static void CancelPending()
    {
        var current=Volatile.Read(ref inFlight);
        try { current?.Cancel(); }
        catch(ObjectDisposedException) { /* The response completed concurrently. */ }
    }

    internal static async Task<Result> Send(Uri endpoint,string report,CancellationToken cancel,HttpMessageHandler? transport=null,string? nickname=null)
    {
        if(Encoding.UTF8.GetByteCount(report)>LimitBytes)return new(Outcome.TooLarge);
        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(cancel);
        if(Interlocked.CompareExchange(ref inFlight,lifetime,null)!=null)return new(Outcome.Busy);
        cancel=lifetime.Token;
        try
        {
            using var client=new HttpClient(transport??new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false})
            {
                Timeout=TimeSpan.FromSeconds(30),MaxResponseContentBufferSize=1024
            };
            using var request=new StringContent(report,Encoding.UTF8,"text/plain");
            client.DefaultRequestHeaders.Add("X-EA-Report","1");
            string name=TitleName(nickname);
            if(name.Length>0)client.DefaultRequestHeaders.Add("X-EA-Nickname",Uri.EscapeDataString(name));
            using var response=await client.PostAsync(endpoint,request,cancel).ConfigureAwait(false);
            if(response.StatusCode==HttpStatusCode.TooManyRequests)return new(Outcome.Busy);
            if(response.StatusCode==HttpStatusCode.RequestEntityTooLarge)return new(Outcome.TooLarge);
            if(response.StatusCode==HttpStatusCode.Created)
            {
                using var json=JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancel).ConfigureAwait(false));
                if(json.RootElement.TryGetProperty("number",out var id) && id.TryGetInt32(out int n) && n>0)
                    return new(Outcome.Created,n);
            }
        }
        catch(Exception) { /* A missing reply does not prove that the issue wasn't created. Never retry silently. */ }
        finally{Interlocked.CompareExchange(ref inFlight,null,lifetime);}
        return new(Outcome.Unconfirmed);
    }
}
