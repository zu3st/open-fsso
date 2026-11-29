using System.Text.Json;
using OpenFsso.Core;

namespace OpenFsso.Receiver;

// Release follows logoff, when the user's Kerberos credentials no longer exist,
// so the endpoint is anonymous. The lease reference returned with each presence
// authorizes it instead.
public static class ReleaseEndpoint
{
    public static async Task<IResult> Run(HttpContext context, SerializedLeases leases, RejectionLog rejections)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        PresenceRequest? request;
        try
        {
            request = await context.Request.ReadFromJsonAsync(WireJson.Default.PresenceRequest, deadline.Token);
        }
        // Not JSON, too large, too slow or cut off. Left uncaught, each would
        // write an error to the log, which anyone could then fill.
        catch (Exception e) when (e is JsonException or InvalidOperationException or BadHttpRequestException or IOException or OperationCanceledException)
        {
            return Results.Json(new PresenceReply(null, ReceiverOptions.LeaseSeconds, "invalid-json"), WireJson.Default.PresenceReply, statusCode: 400);
        }

        if (request == null || context.Connection.RemoteIpAddress == null)
        {
            return Results.BadRequest();
        }

        var decision = await leases.ReleaseAsync(context.Connection.RemoteIpAddress, request, deadline.Token);
        if (decision.Status == 400)
        {
            rejections.SocketClaim(request.ConnectionLocalIp, context.Connection.RemoteIpAddress);
        }

        return Results.Json(decision.Reply, WireJson.Default.PresenceReply, statusCode: decision.Status);
    }
}
