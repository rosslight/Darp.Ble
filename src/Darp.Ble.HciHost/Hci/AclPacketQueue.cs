using System.Buffers;
using Darp.Ble.Hci.Exceptions;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.Hci.Transport;

namespace Darp.Ble.Hci;

using HciHost = Darp.Ble.Hci.Host.HciHost;

/// <summary>
/// Sends L2CAP frames in ACL packets as far as the controller's buffers allow.
/// One frame at a time is split into packets, so the packets of two frames never interleave. Links take turns at frame
/// boundaries, and answers to the peer's ATT and signalling requests go before other frames. A frame is handed off once
/// its first packet got a buffer; from then on it is sent completely while its link is up.
/// </summary>
/// <remarks>
/// A link may fill every buffer, because each one kept back would slow it down. The packets of a peer that accepts no data
/// stay in the controller, though, and on LE only the end of the link gets their buffers back. So a link that stalled is
/// reported while a frame of another link waits for a buffer. This queue ends no links: whoever owns the link takes it
/// down, and <see cref="Flush"/> frees the buffers.
/// <para/>
/// A link stalled when <see cref="StallTicks"/> ticks in a row found that the controller holds packets of it and completed
/// none meanwhile. That assumes that a link which works completes a packet in this time. A full packet may go out in parts
/// of 27 bytes, one for each time the peer listens (Core Vol 6 Part B 4.5.10), so a peer that listens less often than about
/// every 1.7 s can be reported although its link works. Ticks are counted and not time, so a pause of the process, e.g. in
/// a debugger, counts as one.
/// <para/>
/// One thread at a time sends: it takes packets under the lock and hands them off and to the transport outside it, so
/// the hand-off callbacks never run under the queue's lock and the packets keep their order. The callback of a frame always
/// runs before its first packet goes to the transport, so no answer to the frame can arrive earlier. Frames come from the
/// shared array pool and go back once their last packet is sent: the transport copies each packet before
/// <see cref="ITransportLayer.Enqueue"/> returns
/// <para/>
/// A frame is addressed to its <see cref="Link"/> and not to a connection handle: the controller gives the handle of a link
/// that is gone to the next one, which must not get the data of the old one. The host marks a link as down as soon as it
/// knows, and nothing is sent on it from then on; its frames wait for <see cref="Flush"/>, so that its owners learn the
/// reason before their sends fail. The mark is read right before a packet goes to the transport. A packet that is just
/// being given to it is not held back, like one the transport already has: a lock would be held while foreign code runs
/// </remarks>
internal sealed class AclPacketQueue
{
    /// <summary> How many ticks a link may go without completing a packet; less than the 30 s a central waits for an answer that needs the buffer </summary>
    private const int StallTicks = 20;

    /// <summary> The time between two looks at the links, while there are any </summary>
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(1);

    private readonly ITransportLayer _transportLayer;
    private readonly int _maxPacketsInFlight;
    private readonly Action<Exception> _onTransportFailed;
    private readonly ITimer _ticks;

    // Guards the fields below and the links' frames: senders, the controller's completions and link ends all change them
    private readonly Lock _lock = new();
    private readonly List<Link> _links = [];

    // The link whose frame goes next, so the links take turns
    private int _nextLink;

    // The controller's ACL buffers this host may still fill
    private int _freeBuffers;

    // Whether a thread sends; only one does, so the packets keep their order
    private bool _pumping;

    // Why the transport is gone, once it is
    private Exception? _closed;

    /// <param name="transportLayer"> The transport of the packets </param>
    /// <param name="maxPacketSize"> The data bytes of one ACL packet </param>
    /// <param name="maxPacketsInFlight"> The controller's ACL buffers </param>
    /// <param name="timeProvider"> The clock of the ticks </param>
    /// <param name="onTransportFailed"> Called when the transport refused a packet; ends the links, then calls <see cref="Close"/> </param>
    internal AclPacketQueue(
        ITransportLayer transportLayer,
        ushort maxPacketSize,
        int maxPacketsInFlight,
        TimeProvider timeProvider,
        Action<Exception> onTransportFailed
    )
    {
        // What the owner of a stalled link logs and traces does not belong to the start of the host
        using AsyncFlowControl _ = ExecutionContext.SuppressFlow();
        _ticks = timeProvider.CreateTimer(
            _ => ReportStalledLinks(),
            state: null,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan
        );
        _onTransportFailed = onTransportFailed;
        _transportLayer = transportLayer;
        MaxPacketSize = maxPacketSize;
        _maxPacketsInFlight = maxPacketsInFlight;
        _freeBuffers = maxPacketsInFlight;
    }

    /// <summary> The data bytes of one ACL packet </summary>
    public ushort MaxPacketSize { get; }

    /// <summary> A link came up; frames for it are accepted until <see cref="Flush"/> </summary>
    /// <param name="connectionHandle"> The controller's handle of the link </param>
    /// <param name="onStalled"> Called when the link stalled and another one waits, again after the same time. Must not block </param>
    /// <returns> The link, to which its frames are addressed </returns>
    public Link AddLink(ushort connectionHandle, Action onStalled)
    {
        var link = new Link(this, connectionHandle, onStalled);
        lock (_lock)
        {
            _links.Add(link);
            // With other links the timer runs already, and links that come and go must not put its next tick off
            if (_links.Count is 1)
                _ticks.Change(TickInterval, Timeout.InfiniteTimeSpan);
        }
        return link;
    }

    /// <summary> Sends a frame of the link and waits until its first packet got a buffer </summary>
    /// <param name="link"> The link </param>
    /// <param name="frame"> The L2CAP frame in an array of the shared pool; the queue owns it from here on </param>
    /// <param name="length"> The length of the frame </param>
    /// <param name="isAnswer"> Whether the frame answers a request of the peer and goes first </param>
    /// <param name="onHandOff"> Called when the first packet goes to the transport, before an answer to it can arrive. Must not block </param>
    /// <param name="cancellationToken"> Removes the frame unsent while it waits for a buffer </param>
    /// <param name="released"> Removes the frame unsent too, e.g. when its connection ends </param>
    /// <returns> A task that completes once the frame was handed off; synchronously when a buffer is free </returns>
    public ValueTask SendAsync(
        Link link,
        byte[] frame,
        int length,
        bool isAnswer,
        Action? onHandOff,
        CancellationToken cancellationToken,
        CancellationToken released
    )
    {
        Frame? pending = null;
        TaskCompletionSource? handedOff = null;
        lock (_lock)
        {
            if (_closed is not null || link.Queue != this)
            {
                ArrayPool<byte>.Shared.Return(frame);
                return ValueTask.FromException(Closed(link.ConnectionHandle));
            }
            if (cancellationToken.IsCancellationRequested || released.IsCancellationRequested)
            {
                ArrayPool<byte>.Shared.Return(frame);
                return ValueTask.FromCanceled(cancellationToken.IsCancellationRequested ? cancellationToken : released);
            }
            // Nothing waits and the frame fits into one free buffer: this thread sends it, with no object for the wait
            bool sendsAtOnce =
                !_pumping
                && !link.IsDown
                && _freeBuffers > 0
                && length <= MaxPacketSize
                && !_links.Exists(other => other.HasFrame);
            if (sendsAtOnce)
            {
                _pumping = true;
                TakeBuffer(link);
            }
            else
            {
                handedOff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                pending = new Frame(this, frame, length, isAnswer, onHandOff, handedOff);
                link.Enqueue(pending);
                // Under the lock, so no other thread can send the frame after its token was cancelled
                pending.RemoveOnCancellation(cancellationToken, released);
            }
        }
        if (pending is null || handedOff is null)
        {
            HciException? failure = SendNow(link, frame, length, onHandOff);
            return failure is null ? ValueTask.CompletedTask : ValueTask.FromException(failure);
        }
        Pump();
        return new ValueTask(handedOff.Task);
    }

    /// <summary> Sends a one-packet frame on this thread, which took the sender's role and a buffer for it </summary>
    /// <returns> Why the frame did not go out; null when it did </returns>
    private HciException? SendNow(Link link, byte[] frame, int length, Action? onHandOff)
    {
        HciException? failure = Transmit(
            link,
            new HciAclPacket(
                link.ConnectionHandle,
                PacketBoundaryFlag.FirstNonAutoFlushable,
                BroadcastFlag.PointToPoint,
                (ushort)length,
                frame.AsMemory(0, length)
            ),
            onHandOff
        );
        ArrayPool<byte>.Shared.Return(frame);
        // Frames queued meanwhile waited for this thread
        PumpAsSender();
        return failure;
    }

    /// <summary> Sends a frame without waiting, e.g. an answer of this host's ATT server; dropped when its link is gone </summary>
    public void Post(Link link, byte[] frame, int length, bool isAnswer)
    {
        lock (_lock)
        {
            if (_closed is not null || link.Queue != this)
            {
                ArrayPool<byte>.Shared.Return(frame);
                return;
            }
            link.Enqueue(new Frame(this, frame, length, isAnswer, onHandOff: null, handedOff: null));
        }
        Pump();
    }

    [Obsolete("Should be called by the HciHost only")]
    internal void OnHciNumberOfPacketsEvent(HciNumberOfCompletedPacketsEvent hciEvent)
    {
        lock (_lock)
        {
            foreach (HciNumberOfCompletedPackets completed in hciEvent.Handles)
            {
                // A link that went down got its buffers back already
                if (Find(completed.ConnectionHandle) is not { } link)
                    continue;
                int freed = Math.Min(completed.NumCompletedPackets, link.InFlight);
                link.InFlight -= freed;
                if (freed > 0)
                    link.SilentTicks = 0;
                _freeBuffers = Math.Min(_maxPacketsInFlight, _freeBuffers + freed);
            }
        }
        Pump();
    }

    /// <summary> The link went down: its frames fail, and the controller freed its buffers </summary>
    public void Flush(Link link, Exception reason)
    {
        List<Frame> dropped;
        lock (_lock)
        {
            if (link.Queue != this)
                return;
            link.Release();
            int index = _links.IndexOf(link);
            _links.RemoveAt(index);
            if (_nextLink > index)
                _nextLink--;
            _freeBuffers = Math.Min(_maxPacketsInFlight, _freeBuffers + link.InFlight);
            dropped = Drop(link);
        }
        Fail(dropped, reason);
        Pump();
    }

    /// <summary> The transport is gone: every frame fails, and no new one is accepted </summary>
    public void Close(Exception reason)
    {
        List<Frame> dropped = [];
        lock (_lock)
        {
            if (_closed is not null)
                return;
            _closed = reason;
            foreach (Link link in _links)
            {
                link.Release();
                dropped.AddRange(Drop(link));
            }
            _links.Clear();
        }
        Fail(dropped, TransportGone(reason));
        _ticks.Dispose();
    }

    private void TakeBuffer(Link link)
    {
        link.InFlight++;
        _freeBuffers--;
    }

    /// <summary> Becomes the sending thread unless another one is </summary>
    private void Pump()
    {
        lock (_lock)
        {
            if (_pumping)
                return;
            _pumping = true;
        }
        PumpAsSender();
    }

    /// <summary> Sends packets while a link has one and there is a buffer for it </summary>
    private void PumpAsSender()
    {
        while (true)
        {
            Link link;
            Frame frame;
            HciAclPacket packet;
            bool first;
            bool last;
            lock (_lock)
            {
                if (_closed is not null || NextLink() is not { } next)
                {
                    _pumping = false;
                    return;
                }
                link = next;
                frame = link.Sending ?? link.StartNextFrame();
                int count = Math.Min(MaxPacketSize, frame.Length - frame.Offset);
                first = frame.Offset == 0;
                packet = new HciAclPacket(
                    link.ConnectionHandle,
                    first ? PacketBoundaryFlag.FirstNonAutoFlushable : PacketBoundaryFlag.ContinuingFragment,
                    BroadcastFlag.PointToPoint,
                    (ushort)count,
                    frame.Bytes.AsMemory(frame.Offset, count)
                );
                TakeBuffer(link);
                frame.Offset += count;
                last = frame.Offset >= frame.Length;
                if (last)
                    link.Sending = null;
            }
            HciException? failure = Transmit(link, packet, first ? frame.OnHandOff : null);
            if (failure is not null)
                frame.Fail(failure);
            else if (first)
                frame.CompleteHandOff();
            if (last)
                ArrayPool<byte>.Shared.Return(frame.Bytes);
        }
    }

    /// <summary> Reports the links that stalled while another one waits for a buffer. Each counts from zero again, as it may stay up </summary>
    private void ReportStalledLinks()
    {
        List<Link> stalled;
        lock (_lock)
        {
            // One tick at a time, so a pause of the process counts as one
            if (_links.Count > 0)
                _ticks.Change(TickInterval, Timeout.InfiniteTimeSpan);
            foreach (Link link in _links.Where(link => link.InFlight > 0))
                link.SilentTicks++;
            if (_freeBuffers > 0)
                return;
            stalled = _links.FindAll(link =>
                link.SilentTicks >= StallTicks && _links.Exists(other => other != link && other.HasFrame)
            );
            foreach (Link link in stalled)
                link.SilentTicks = 0;
        }
        foreach (Link link in stalled)
            link.OnStalled();
    }

    /// <summary> Gives a packet to the transport, unless its link went down since it was taken: its handle may be another one's by now </summary>
    /// <remarks> A hand-off that fails counts as a refused packet: the request would not know that its answer may come </remarks>
    /// <returns> Why the packet did not go out; null when it did, or when its link went down </returns>
    private HciException? Transmit(Link link, HciAclPacket packet, Action? onHandOff)
    {
        try
        {
            onHandOff?.Invoke();
            if (!link.IsDown)
                _transportLayer.Enqueue(packet);
            return null;
        }
        catch (Exception e)
        {
            // The host ends the links before it closes this queue, so their owners know why the frames fail
            _onTransportFailed(e);
            return TransportGone(e);
        }
    }

    /// <summary> The link whose packet goes next: the rest of a frame, then answers, and the links take turns </summary>
    private Link? NextLink()
    {
        if (_freeBuffers == 0)
            return null;
        if (_links.Find(link => link is { Sending: not null, IsDown: false }) is { } unfinished)
            return unfinished;
        foreach (bool answers in (ReadOnlySpan<bool>)[true, false])
        {
            for (var i = 0; i < _links.Count; i++)
            {
                int index = (_nextLink + i) % _links.Count;
                Link link = _links[index];
                if (link.IsDown)
                    continue;
                LinkedList<Frame> frames = answers ? link.Answers : link.Frames;
                // The frame's token may be cancelled while another thread is still about to run the callback that removes it
                while (frames.First is { Value.IsCancelled: true } cancelled)
                    cancelled.Value.Cancel();
                if (frames.Count == 0)
                    continue;
                _nextLink = (index + 1) % _links.Count;
                return link;
            }
        }
        return null;
    }

    /// <summary> Removes a frame that still waits for a buffer </summary>
    private bool TryRemove(Frame frame)
    {
        lock (_lock)
        {
            if (frame.IsHandedOff || frame.Node.List is not { } list)
                return false;
            list.Remove(frame.Node);
            // Both tokens may live much longer than the frame, e.g. the connection's
            frame.StopWatchingTokens();
        }
        ArrayPool<byte>.Shared.Return(frame.Bytes);
        return true;
    }

    /// <summary> Takes the waiting frames of a link that is gone out of the queue and returns their bytes to the pool. Those of a frame that is half sent never go back, as the sending thread may still read them </summary>
    private List<Frame> Drop(Link link)
    {
        List<Frame> dropped = [];
        foreach (LinkedList<Frame> frames in (ReadOnlySpan<LinkedList<Frame>>)[link.Answers, link.Frames])
        {
            dropped.AddRange(frames);
            frames.Clear();
        }
        foreach (Frame frame in dropped)
            ArrayPool<byte>.Shared.Return(frame.Bytes);
        return dropped;
    }

    private static void Fail(List<Frame> frames, Exception reason)
    {
        foreach (Frame frame in frames)
            frame.Fail(reason);
    }

    /// <summary> The link the controller means with a handle; its events arrive in order, so it is the one that is up </summary>
    private Link? Find(ushort connectionHandle)
    {
        foreach (Link link in _links)
        {
            if (link.ConnectionHandle == connectionHandle)
                return link;
        }
        return null;
    }

    private HciException Closed(ushort connectionHandle) =>
        _closed is not null ? TransportGone(_closed) : new HciException($"The link 0x{connectionHandle:X3} is down");

    private static HciException TransportGone(Exception reason) => new("The HCI transport is gone", reason);

    /// <summary> A link that came up; only the queue uses what is in it </summary>
    internal sealed class Link(AclPacketQueue queue, ushort connectionHandle, Action onStalled)
    {
        // Set by the host, read by the sending thread
        private volatile bool _isDown;

        public Action OnStalled { get; } = onStalled;
        public ushort ConnectionHandle { get; } = connectionHandle;
        public LinkedList<Frame> Answers { get; } = new();
        public LinkedList<Frame> Frames { get; } = new();

        /// <summary> The packets of this link in the controller's buffers </summary>
        public int InFlight { get; set; }

        /// <summary> The ticks since the controller completed a packet of the link, as far as it held one </summary>
        public int SilentTicks { get; set; }

        /// <summary> The frame being split into packets; only one link has one, and the next frame starts once it is sent completely </summary>
        public Frame? Sending { get; set; }

        /// <summary> Whether the link has a frame to send; those of a link that is down only wait for <see cref="Flush"/> </summary>
        public bool HasFrame => !_isDown && (Sending is not null || Answers.Count > 0 || Frames.Count > 0);

        /// <summary> The queue that accepts frames of the link, null after <see cref="Flush"/>; changes under the queue's lock </summary>
        public AclPacketQueue? Queue { get; private set; } = queue;

        /// <summary> Whether nothing is sent on the link any more, as its handle may be another one's </summary>
        public bool IsDown => _isDown;

        /// <summary> The host knows that the link is down; <see cref="Flush"/> follows once its owners know too </summary>
        public void GoDown() => _isDown = true;

        /// <summary> The queue accepts no more frames of the link </summary>
        public void Release()
        {
            _isDown = true;
            Queue = null;
        }

        public void Enqueue(Frame frame) => (frame.IsAnswer ? Answers : Frames).AddLast(frame.Node);

        /// <summary> Takes the next frame out of the queue, answers first </summary>
        public Frame StartNextFrame()
        {
            LinkedList<Frame> frames = Answers.Count > 0 ? Answers : Frames;
            if (frames.First is not { } first)
                throw new InvalidOperationException("The link has no frame to send");
            frames.Remove(first);
            Sending = first.Value;
            Sending.MarkHandedOff();
            return Sending;
        }
    }

    /// <summary> An L2CAP frame that waits or is being sent; only the queue uses it </summary>
    internal sealed class Frame
    {
        private readonly AclPacketQueue _queue;
        private readonly TaskCompletionSource? _handedOff;
        private CancellationTokenRegistration _registration;
        private CancellationTokenRegistration _releasedRegistration;

        public Frame(
            AclPacketQueue queue,
            byte[] bytes,
            int length,
            bool isAnswer,
            Action? onHandOff,
            TaskCompletionSource? handedOff
        )
        {
            _queue = queue;
            OnHandOff = onHandOff;
            _handedOff = handedOff;
            Bytes = bytes;
            Length = length;
            IsAnswer = isAnswer;
            Node = new LinkedListNode<Frame>(this);
        }

        public byte[] Bytes { get; }
        public int Length { get; }

        /// <summary> Called right before the first packet goes to the transport </summary>
        public Action? OnHandOff { get; }

        /// <summary> Whether the frame answers a request of the peer </summary>
        public bool IsAnswer { get; }
        public int Offset { get; set; }
        public LinkedListNode<Frame> Node { get; }

        /// <summary> Set under the queue's lock once the frame left the queue for the transport </summary>
        public bool IsHandedOff { get; private set; }

        public bool IsCancelled =>
            _registration.Token.IsCancellationRequested || _releasedRegistration.Token.IsCancellationRequested;

        public void MarkHandedOff() => IsHandedOff = true;

        /// <summary> Under the queue's lock, once the frame is queued: a cancelled token removes it while it waits </summary>
        public void RemoveOnCancellation(CancellationToken cancellationToken, CancellationToken released)
        {
            _registration = cancellationToken.UnsafeRegister(
                static (state, token) => (state as Frame)?.Cancel(token),
                this
            );
            _releasedRegistration = released.UnsafeRegister(
                static (state, token) => (state as Frame)?.Cancel(token),
                this
            );
            // A source that is cancelled and disposed while the frame registers drops the registration without a word
            if (cancellationToken.IsCancellationRequested)
                Cancel(cancellationToken);
            // A token cancelled meanwhile removed the frame right here
            if (Node.List is null)
                StopWatchingTokens();
        }

        public void StopWatchingTokens()
        {
            _registration.Unregister();
            _releasedRegistration.Unregister();
        }

        /// <summary> Outside the queue's lock: tells the caller its frame is on its way </summary>
        public void CompleteHandOff()
        {
            StopWatchingTokens();
            _handedOff?.TrySetResult();
        }

        public void Fail(Exception reason)
        {
            StopWatchingTokens();
            _handedOff?.TrySetException(reason);
        }

        /// <summary> Removes the waiting frame whose token is cancelled </summary>
        public void Cancel() =>
            Cancel(_registration.Token.IsCancellationRequested ? _registration.Token : _releasedRegistration.Token);

        private void Cancel(CancellationToken cancellationToken)
        {
            if (_queue.TryRemove(this))
                _handedOff?.TrySetCanceled(cancellationToken);
        }
    }
}
