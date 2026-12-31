// Copyright (c) Andrew Arnott. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System;
using System.Buffers;
using System.IO;
using System.Threading.Tasks;
using MessagePack;
using Microsoft.VisualStudio.Threading;
using Nerdbank.Streams;
using Xunit;

[InheritsTests]
[NotInParallel(nameof(MultiplexingStreamV3Tests))]
public class MultiplexingStreamV3Tests : MultiplexingStreamV2Tests
{
    private const int ControlCodeOffer = 0;
    private const int ControlCodeOfferAccepted = 1;
    private const int ControlCodeChannelWindowAdjust = 7;

    protected override int ProtocolMajorVersion => 3;

    /// <summary>
    /// Verify the <see cref="MultiplexingStream.Create(System.IO.Stream, MultiplexingStream.Options?)"/> method,
    /// since all the inherited tests run based on the <see cref="MultiplexingStream.CreateAsync(System.IO.Stream, MultiplexingStream.Options?, System.Threading.CancellationToken)"/> method.
    /// </summary>
    [Test]
    public async Task Create()
    {
        (Stream, Stream) pair = FullDuplexStream.CreatePair();
        var mx1 = MultiplexingStream.Create(pair.Item1);
        var mx2 = MultiplexingStream.Create(pair.Item2);

        await Task.WhenAll(mx1.OfferChannelAsync("test"), mx2.AcceptChannelAsync("test"));
        await mx1.DisposeAsync();
        await mx2.DisposeAsync();
    }

    [Test]
    public override async Task SeededChannels()
    {
        (Stream, Stream) pair = FullDuplexStream.CreatePair();
        var options = new MultiplexingStream.Options
        {
            ProtocolMajorVersion = this.ProtocolMajorVersion,
            SeededChannels =
            {
               new MultiplexingStream.ChannelOptions { },
               new MultiplexingStream.ChannelOptions { },
            },
        };
        var mx1 = MultiplexingStream.Create(pair.Item1, options);
        var mx2 = MultiplexingStream.Create(pair.Item2, options);

        MultiplexingStream.Channel? channel1_0 = mx1.AcceptChannel(0);
        MultiplexingStream.Channel? channel1_1 = mx1.AcceptChannel(1);
        MultiplexingStream.Channel? channel2_0 = mx2.AcceptChannel(0);
        MultiplexingStream.Channel? channel2_1 = mx2.AcceptChannel(1);

        await this.TransmitAndVerifyAsync(channel1_0.AsStream(), channel2_0.AsStream(), new byte[] { 1, 2, 3 });
        await this.TransmitAndVerifyAsync(channel1_1.AsStream(), channel2_1.AsStream(), new byte[] { 4, 5, 6 });
    }

    [Test]
    [Arguments((sbyte)2)]
    [Arguments((sbyte)-2)]
    [Arguments(sbyte.MinValue)]
    public async Task UndefinedChannelSource_FaultsStream(sbyte invalidSource)
    {
        (Stream stream, Stream peer) = FullDuplexStream.CreatePair();
        await using var mx = MultiplexingStream.Create(stream, new MultiplexingStream.Options { ProtocolMajorVersion = this.ProtocolMajorVersion });

        byte[] payload = SerializeOfferPayload("bad-source", 1024);
        await WriteRawV3FrameAsync(peer, ControlCodeOffer, 1, invalidSource, payload);

        await Assert.ThrowsAsync<MultiplexingProtocolException>(() => mx.Completion.WithCancellation(this.TimeoutToken));
    }

    [Test]
    [Arguments((sbyte)MultiplexingStream.ChannelSource.Remote)]
    [Arguments((sbyte)MultiplexingStream.ChannelSource.Seeded)]
    public async Task OfferWithInvalidSource_FaultsStream(sbyte wireSource)
    {
        (Stream stream, Stream peer) = FullDuplexStream.CreatePair();
        await using var mx = MultiplexingStream.Create(stream, new MultiplexingStream.Options { ProtocolMajorVersion = this.ProtocolMajorVersion });

        byte[] payload = SerializeOfferPayload("forged-source", long.MaxValue);
        await WriteRawV3FrameAsync(peer, ControlCodeOffer, 1, wireSource, payload);

        await Assert.ThrowsAsync<MultiplexingProtocolException>(() => mx.Completion.WithCancellation(this.TimeoutToken));
    }

    [Test]
    public async Task OfferWithDuplicateChannelId_FaultsStream()
    {
        (Stream stream, Stream peer) = FullDuplexStream.CreatePair();
        await using var mx = MultiplexingStream.Create(stream, new MultiplexingStream.Options { ProtocolMajorVersion = this.ProtocolMajorVersion });

        byte[] payload1 = SerializeOfferPayload("first", 1024);
        byte[] payload2 = SerializeOfferPayload("second", 1024);
        await WriteRawV3FrameAsync(peer, ControlCodeOffer, 42, (sbyte)MultiplexingStream.ChannelSource.Local, payload1);

        // Start a pending accept for the second name to verify duplicate-ID rejection happens before completing waiters.
        Task<MultiplexingStream.Channel> pendingAccept = mx.AcceptChannelAsync("second", this.TimeoutToken);

        await WriteRawV3FrameAsync(peer, ControlCodeOffer, 42, (sbyte)MultiplexingStream.ChannelSource.Local, payload2);

        await Assert.ThrowsAsync<MultiplexingProtocolException>(() => mx.Completion.WithCancellation(this.TimeoutToken));
        await Assert.ThrowsAnyAsync<Exception>(() => pendingAccept.WithCancellation(this.TimeoutToken));
    }

    [Test]
    [Arguments((sbyte)MultiplexingStream.ChannelSource.Local)]
    [Arguments((sbyte)MultiplexingStream.ChannelSource.Seeded)]
    public async Task OfferAcceptedWithInvalidSource_FaultsStream(sbyte wireSource)
    {
        (Stream stream, Stream peer) = FullDuplexStream.CreatePair();
        await using var mx = MultiplexingStream.Create(
            stream,
            new MultiplexingStream.Options
            {
                ProtocolMajorVersion = this.ProtocolMajorVersion,
                SeededChannels = { new MultiplexingStream.ChannelOptions() },
            });

        // First establish a legitimate remote-offered channel (ID 1, wire source Local -> Remote locally)
        // so that a forged OfferAccepted targeting it would match an existing openChannels entry if source were not checked.
        await WriteRawV3FrameAsync(peer, ControlCodeOffer, 1, (sbyte)MultiplexingStream.ChannelSource.Local, SerializeOfferPayload("remote-ch", 1024));

        ulong targetId = wireSource == (sbyte)MultiplexingStream.ChannelSource.Seeded ? 0UL : 1UL;
        await WriteRawV3FrameAsync(peer, ControlCodeOfferAccepted, targetId, wireSource, SerializeAcceptancePayload(1024));

        await Assert.ThrowsAsync<MultiplexingProtocolException>(() => mx.Completion.WithCancellation(this.TimeoutToken));
    }

    [Test]
    [Arguments(0L)]
    [Arguments(-1L)]
    [Arguments(long.MinValue)]
    public async Task OfferWithNonPositiveWindowSize_FaultsStream(long invalidWindowSize)
    {
        (Stream stream, Stream peer) = FullDuplexStream.CreatePair();
        await using var mx = MultiplexingStream.Create(stream, new MultiplexingStream.Options { ProtocolMajorVersion = this.ProtocolMajorVersion });

        byte[] payload = SerializeOfferPayload("bad-window", invalidWindowSize);
        await WriteRawV3FrameAsync(peer, ControlCodeOffer, 1, (sbyte)MultiplexingStream.ChannelSource.Local, payload);

        await Assert.ThrowsAsync<MultiplexingProtocolException>(() => mx.Completion.WithCancellation(this.TimeoutToken));
    }

    [Test]
    [Arguments(0L)]
    [Arguments(-1L)]
    [Arguments(long.MinValue)]
    public async Task OfferAcceptedWithNonPositiveWindowSize_FaultsStream(long invalidWindowSize)
    {
        (Stream stream, Stream peer) = FullDuplexStream.CreatePair();
        await using var mx = MultiplexingStream.Create(stream, new MultiplexingStream.Options { ProtocolMajorVersion = this.ProtocolMajorVersion });

        // Offer a local channel (ID 1, Local locally -> Remote on the wire from peer's perspective).
        MultiplexingStream.Channel localChannel = mx.CreateChannel(new MultiplexingStream.ChannelOptions());
        byte[] payload = SerializeAcceptancePayload(invalidWindowSize);
        await WriteRawV3FrameAsync(peer, ControlCodeOfferAccepted, localChannel.QualifiedId.Id, (sbyte)MultiplexingStream.ChannelSource.Remote, payload);

        await Assert.ThrowsAsync<MultiplexingProtocolException>(() => mx.Completion.WithCancellation(this.TimeoutToken));
    }

    [Test]
    [Arguments(0L)]
    [Arguments(-1L)]
    [Arguments(long.MinValue)]
    public async Task ChannelWindowAdjustWithNonPositiveWindowSize_FaultsStream(long invalidWindowSize)
    {
        (Stream stream, Stream peer) = FullDuplexStream.CreatePair();
        await using var mx = MultiplexingStream.Create(stream, new MultiplexingStream.Options { ProtocolMajorVersion = this.ProtocolMajorVersion });

        await WriteRawV3FrameAsync(peer, ControlCodeOffer, 1, (sbyte)MultiplexingStream.ChannelSource.Local, SerializeOfferPayload("ch", 1024));
        await WriteRawV3FrameAsync(peer, ControlCodeChannelWindowAdjust, 1, (sbyte)MultiplexingStream.ChannelSource.Local, SerializeWindowSizePayload(invalidWindowSize));

        await Assert.ThrowsAsync<MultiplexingProtocolException>(() => mx.Completion.WithCancellation(this.TimeoutToken));
    }

    [Test]
    public async Task MaxValueWindowSize_DoesNotOverflowPauseThreshold()
    {
        (Stream stream1, Stream stream2) = FullDuplexStream.CreatePair();
        var options = new MultiplexingStream.Options
        {
            ProtocolMajorVersion = this.ProtocolMajorVersion,
            DefaultChannelReceivingWindowSize = long.MaxValue,
            MaxChannelReceivingWindowSize = long.MaxValue,
        };
        await using var mx1 = MultiplexingStream.Create(stream1, options);
        await using var mx2 = MultiplexingStream.Create(stream2, options);

        Task<MultiplexingStream.Channel> offerTask = mx1.OfferChannelAsync("max-window", this.TimeoutToken);
        Task<MultiplexingStream.Channel> acceptTask = mx2.AcceptChannelAsync("max-window", this.TimeoutToken);
        MultiplexingStream.Channel ch1 = await offerTask.WithCancellation(this.TimeoutToken);
        MultiplexingStream.Channel ch2 = await acceptTask.WithCancellation(this.TimeoutToken);

        await this.TransmitAndVerifyAsync(ch1.AsStream(), ch2.AsStream(), new byte[] { 1, 2, 3, 4 });
    }

    private static byte[] SerializeOfferPayload(string name, long remoteWindowSize)
    {
        using var buffer = new Sequence<byte>();
        var writer = new MessagePackWriter(buffer);
        writer.WriteArrayHeader(2);
        writer.Write(name);
        writer.Write(remoteWindowSize);
        writer.Flush();
        return buffer.AsReadOnlySequence.ToArray();
    }

    private static byte[] SerializeAcceptancePayload(long remoteWindowSize)
    {
        using var buffer = new Sequence<byte>();
        var writer = new MessagePackWriter(buffer);
        writer.WriteArrayHeader(1);
        writer.Write(remoteWindowSize);
        writer.Flush();
        return buffer.AsReadOnlySequence.ToArray();
    }

    private static byte[] SerializeWindowSizePayload(long windowSize)
    {
        using var buffer = new Sequence<byte>();
        var writer = new MessagePackWriter(buffer);
        writer.WriteArrayHeader(1);
        writer.Write(windowSize);
        writer.Flush();
        return buffer.AsReadOnlySequence.ToArray();
    }

    private static async Task WriteRawV3FrameAsync(Stream target, int controlCode, ulong channelId, sbyte channelSource, byte[] payload)
    {
        using var buffer = new Sequence<byte>();
        var writer = new MessagePackWriter(buffer);
        writer.WriteArrayHeader(payload.Length > 0 ? 4 : 3);
        writer.Write(controlCode);
        writer.Write(channelId);
        writer.Write(channelSource);
        if (payload.Length > 0)
        {
            writer.Write(payload);
        }

        writer.Flush();
        byte[] bytes = buffer.AsReadOnlySequence.ToArray();
        await target.WriteAsync(bytes, 0, bytes.Length);
        await target.FlushAsync();
    }
}
