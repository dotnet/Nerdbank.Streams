// Copyright (c) Andrew Arnott. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System.IO.Pipelines;
using System.Reflection;
using Microsoft.VisualStudio.Threading;
using Nerdbank.Streams;
using NSubstitute;
using Xunit;

public class MultiplexingStreamBasicTests : TestBase
{
    public MultiplexingStreamBasicTests(ITestOutputHelper logger)
        : base(logger)
    {
    }

    [Fact]
    public async Task Ctor_ThrowsOnNull()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => MultiplexingStream.CreateAsync(null!, this.TimeoutToken));
    }

    [Fact]
    public async Task Stream_CanWriteFalse_Rejected()
    {
        Stream readonlyStreamMock = Substitute.For<Stream>();
        readonlyStreamMock.CanRead.Returns(true);
        await Assert.ThrowsAsync<ArgumentException>(() => MultiplexingStream.CreateAsync(readonlyStreamMock, this.TimeoutToken)).WithCancellation(this.TimeoutToken);
    }

    [Fact]
    public async Task Stream_CanReadFalse_Rejected()
    {
        Stream writeOnlyStreamMock = Substitute.For<Stream>();
        writeOnlyStreamMock.CanWrite.Returns(true);
        await Assert.ThrowsAsync<ArgumentException>(() => MultiplexingStream.CreateAsync(writeOnlyStreamMock, this.TimeoutToken)).WithCancellation(this.TimeoutToken);
    }

    [Fact]
    public async Task ChannelWriterSemaphore_IsNotDoubleReleasedOnContentAndCompletion()
    {
        (Stream stream1, Stream stream2) = FullDuplexStream.CreatePair();
        var options = new MultiplexingStream.Options { ProtocolMajorVersion = 3 };
        await using var mx1 = MultiplexingStream.Create(stream1, options);
        await using var mx2 = MultiplexingStream.Create(stream2, options);

        Task<MultiplexingStream.Channel> offerTask = mx1.OfferChannelAsync("semaphore-test", this.TimeoutToken);
        Task<MultiplexingStream.Channel> acceptTask = mx2.AcceptChannelAsync("semaphore-test", this.TimeoutToken);
        MultiplexingStream.Channel sender = await offerTask.WithCancellation(this.TimeoutToken);
        MultiplexingStream.Channel receiver = await acceptTask.WithCancellation(this.TimeoutToken);

        AsyncSemaphore semaphore = GetWriterSemaphore(receiver);
        AsyncManualResetEvent writerCompleted = GetWriterCompletedEvent(receiver);

        // Send multiple frames sequentially to verify OnContentAsync releases the semaphore on each frame.
        for (int i = 0; i < 3; i++)
        {
            await sender.Output.WriteAsync(new byte[] { (byte)(i + 1) }, this.TimeoutToken);
            ReadResult read = await receiver.Input.ReadAsync(this.TimeoutToken);
            Assert.Equal(1, read.Buffer.Length);
            receiver.Input.AdvanceTo(read.Buffer.End);
        }

        using (await semaphore.EnterAsync(this.TimeoutToken))
        {
            Assert.Equal(0, semaphore.CurrentCount);
        }

        Assert.Equal(1, semaphore.CurrentCount);

        // Completing sender.Output triggers OnContentWritingCompleted on the receiver.
        await sender.Output.CompleteAsync();
        while (true)
        {
            ReadResult read = await receiver.Input.ReadAsync(this.TimeoutToken);
            receiver.Input.AdvanceTo(read.Buffer.End);
            if (read.IsCompleted)
            {
                break;
            }
        }

        // Wait for OnContentWritingCompleted to finish exiting its rental scope and signal completion.
        await writerCompleted.WaitAsync(this.TimeoutToken);
        using (await semaphore.EnterAsync(this.TimeoutToken))
        {
            Assert.Equal(0, semaphore.CurrentCount);
        }

        Assert.Equal(1, semaphore.CurrentCount);

        // Disposing sender triggers OnChannelTerminatedAsync on the receiver.
        sender.Dispose();
        await receiver.Output.CompleteAsync();
        await receiver.Completion.WithCancellation(this.TimeoutToken);
        using (await semaphore.EnterAsync(this.TimeoutToken))
        {
            Assert.Equal(0, semaphore.CurrentCount);
        }

        Assert.Equal(1, semaphore.CurrentCount);
    }

    [Fact]
    public async Task ChannelWriterSemaphore_IsHeldWhileOnContentAsyncFlushes()
    {
        (Stream stream1, Stream stream2) = FullDuplexStream.CreatePair();
        var options = new MultiplexingStream.Options { ProtocolMajorVersion = 1 };
        Task<MultiplexingStream> mx1Task = MultiplexingStream.CreateAsync(stream1, options, this.TimeoutToken);
        Task<MultiplexingStream> mx2Task = MultiplexingStream.CreateAsync(stream2, options, this.TimeoutToken);
        await using MultiplexingStream mx1 = await mx1Task;
        await using MultiplexingStream mx2 = await mx2Task;

        Task<MultiplexingStream.Channel> offerTask = mx1.OfferChannelAsync("flush-lock-test", this.TimeoutToken);
        Task<MultiplexingStream.Channel> acceptTask = mx2.AcceptChannelAsync("flush-lock-test", this.TimeoutToken);
        MultiplexingStream.Channel sender = await offerTask.WithCancellation(this.TimeoutToken);
        MultiplexingStream.Channel receiver = await acceptTask.WithCancellation(this.TimeoutToken);

        AsyncSemaphore semaphore = GetWriterSemaphore(receiver);
        AsyncManualResetEvent writerCompleted = GetWriterCompletedEvent(receiver);

        // Write enough data to exceed PipeOptions.Default.PauseWriterThreshold (64 KB) so V1 OnContentAsync pauses in FlushAsync.
        const int PayloadSize = 256 * 1024;
        byte[] payload = new byte[PayloadSize];
        Task sendTask = Task.Run(
            async () =>
            {
                await sender.Output.WriteAsync(payload, this.TimeoutToken);
                await sender.Output.CompleteAsync();
            },
            this.TimeoutToken);

        // Wait until the receiving pipe has buffered at least 64 KB without advancing, meaning OnContentAsync is paused on FlushAsync.
        while (true)
        {
            if (receiver.Input.TryRead(out ReadResult peek))
            {
                long buffered = peek.Buffer.Length;
                receiver.Input.AdvanceTo(peek.Buffer.Start);
                if (buffered >= 65536)
                {
                    break;
                }
            }

            await Task.Delay(10, this.TimeoutToken);
        }

        // While OnContentAsync is suspended inside FlushAsync, the writer semaphore must be held (CurrentCount == 0).
        Assert.Equal(0, semaphore.CurrentCount);

        // Drain all received data and verify the semaphore returns to 1.
        long totalRead = 0;
        while (true)
        {
            ReadResult read = await receiver.Input.ReadAsync(this.TimeoutToken);
            totalRead += read.Buffer.Length;
            receiver.Input.AdvanceTo(read.Buffer.End);
            if (read.IsCompleted)
            {
                break;
            }
        }

        await sendTask.WithCancellation(this.TimeoutToken);
        await writerCompleted.WaitAsync(this.TimeoutToken);
        Assert.Equal(PayloadSize, totalRead);
        using (await semaphore.EnterAsync(this.TimeoutToken))
        {
            Assert.Equal(0, semaphore.CurrentCount);
        }

        Assert.Equal(1, semaphore.CurrentCount);
    }

    private static AsyncSemaphore GetWriterSemaphore(MultiplexingStream.Channel channel)
    {
        FieldInfo? field = typeof(MultiplexingStream.Channel).GetField("mxStreamIOWriterSemaphore", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return Assert.IsType<AsyncSemaphore>(field.GetValue(channel));
    }

    private static AsyncManualResetEvent GetWriterCompletedEvent(MultiplexingStream.Channel channel)
    {
        FieldInfo? field = typeof(MultiplexingStream.Channel).GetField("mxStreamIOWriterCompleted", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return Assert.IsType<AsyncManualResetEvent>(field.GetValue(channel));
    }
}
