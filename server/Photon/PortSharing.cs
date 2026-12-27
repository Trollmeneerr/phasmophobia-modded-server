using System.Buffers;
using System.IO.Pipelines;
using Microsoft.AspNetCore.Connections;
using PhasmoServer.Voice;

namespace PhasmoServer.Photon;

/// <summary>Lets HTTPS, Photon and voice over TCP share one port: the first byte of a connection tells them apart.</summary>
public static class PortSharing
{
    private static readonly TimeSpan FirstByteTimeout = TimeSpan.FromSeconds(15);

    public static void UsePhoton(this IConnectionBuilder builder, PhotonServer photon, VoiceRelay voice) => builder.Use(next => async connection =>
    {
        PipeReader input = connection.Transport.Input;
        byte first;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(connection.ConnectionClosed);
            timeout.CancelAfter(FirstByteTimeout);
            ReadResult read = await input.ReadAsync(timeout.Token);
            if (read.Buffer.IsEmpty) return;
            first = read.Buffer.FirstSpan[0];
            input.AdvanceTo(read.Buffer.Start); // leave the data for whoever handles the connection
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            return;
        }

        if (first is 0xFB or 0xF0) await photon.Serve(connection);
        else if (first == VoiceRelay.FirstTcpByte) await voice.Serve(connection);
        else await next(connection);
    });
}
