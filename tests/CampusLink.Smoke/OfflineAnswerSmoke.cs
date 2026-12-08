using CampusLink.Core;
using System.Net;

internal static class OfflineAnswerSmoke
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    internal static async Task RunAsync(CancellationToken token)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(35));
        var ct = budget.Token;
        var deadline = TimeSpan.FromSeconds(3);
        // No STUN, DNS, proxy or cloud requests are needed for this pairing.
        using var host = new BrowserRtc(true, useStun: false);
        using var guest = new BrowserRtc(false, useStun: false);
        using var listener = OfflineAnswerListener.Open(IPAddress.IPv6Loopback, ["2001:db8::1"]);
        var offer = new BrowserInvitation(1, "offer", Guid.NewGuid(), "邀请方",
            DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds(), await host.LocalDescriptionAsync(true, ct))
            { Direct = listener.Route };
        var imported = BrowserInvitation.Parse(WebInvitationLink.Parse(offer.Link()));
        Check(imported.Direct?.Fingerprint == listener.Route.Fingerprint &&
            imported.Direct.Port == listener.Route.Port &&
            BrowserInvitation.Parse(WebInvitationLink.Parse(offer.Link(compatible:true))).Direct is null,
            "IPv6 route was not carried in the short invite or leaked into the compatibility link");
        guest.RemoteDescription(imported.Sdp, true);
        var answer = imported with { Type="answer", Name="加入方", Sdp=await guest.LocalDescriptionAsync(false, ct), Direct=null };
        var endpoint = new IPEndPoint(IPAddress.IPv6Loopback, listener.Route.Port);
        var pin = Convert.FromHexString(listener.Route.Fingerprint);
        var receive = listener.ReceiveAsync(offer, ct);
        var wrongPin = await OfflineAnswerListener.SendToAsync(endpoint, new byte[pin.Length], answer.AnswerPayload(),
            () => throw new InvalidOperationException("Sent an answer to an unpinned peer"), ct, deadline);
        Check(wrongPin.Result == OfflineAnswerResult.Unavailable && !receive.IsCompleted,
            "An unrelated certificate authenticated or consumed the invitation");
        var wrongAnswer = answer with { Id=Guid.NewGuid() };
        var wrongId = await OfflineAnswerListener.SendToAsync(endpoint, pin, wrongAnswer.AnswerPayload(),
            () => throw new InvalidOperationException("An unrelated invitation was accepted"), ct, deadline);
        Check(wrongId.Result == OfflineAnswerResult.Unavailable && !receive.IsCompleted, "Bad invitation consumed the listener");
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivery = OfflineAnswerListener.SendToAsync(endpoint, pin, answer.AnswerPayload(), () => pending.TrySetResult(), ct, deadline);
        Check(await Task.WhenAny(receive,delivery) == receive, "Guest could not deliver a valid answer to the pinned IPv6 listener");
        using (var request = await receive)
        {
            await pending.Task.WaitAsync(ct);
            Check(!delivery.IsCompleted && request.Answer == answer, "Answer changed or did not wait for consent");
            await request.RespondAsync(true, ct);
            Check((await delivery).Result == OfflineAnswerResult.Accepted, "Guest did not see acceptance");
            host.RemoteDescription(request.Answer.Sdp, false);
        }
        await Task.WhenAll(host.WaitOpenAsync(ct), guest.WaitOpenAsync(ct));
        Console.WriteLine("PASS Windows offline answer returns over pinned IPv6 and opens WebRTC without STUN after consent");

        var unreachable = await OfflineAnswerListener.SendToAsync(endpoint, pin, answer.AnswerPayload(),
            () => throw new InvalidOperationException("Listener was still open after acceptance"), ct, deadline);
        var manual = BrowserInvitation.Parse(WebInvitationLink.Parse(answer.Link()));
        Check(unreachable.Result == OfflineAnswerResult.Unavailable &&
            manual == answer, "Unreachable IPv6 must leave a working manual answer");
        var invalidRoute = offer with { Direct = new(["::1","::ffff:127.0.0.1","fe80::1%2"], endpoint.Port, offer.Direct!.Fingerprint) };
        Check(await OfflineAnswerListener.TrySendAsync(invalidRoute, answer, () => throw new InvalidOperationException(), ct)
              == OfflineAnswerResult.Unavailable, "Non-routable IPv6 route was not ignored");
        using var rejectListener = OfflineAnswerListener.Open(IPAddress.IPv6Loopback, ["2001:db8::1"]);
        var reject = OfflineAnswerListener.SendToAsync(new(IPAddress.IPv6Loopback,rejectListener.Route.Port),
            Convert.FromHexString(rejectListener.Route.Fingerprint),answer.AnswerPayload(), () => { }, ct,deadline);
        using (var request = await rejectListener.ReceiveAsync(offer,ct))
        {
            await request.RespondAsync(false,ct);
            Check((await reject).Result == OfflineAnswerResult.Rejected, "An explicit rejection was treated as a network failure");
        }
        Console.WriteLine("PASS rejected direct answers stay rejected; unreachable routes keep the manual answer");
    }
}
