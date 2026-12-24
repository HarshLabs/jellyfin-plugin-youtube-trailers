using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.YouTubeTrailers.Services;

/// <summary>
/// Who may run a build (yt-dlp resolve + ffmpeg) right now.
///
/// Two lanes. Background work (library sweep, new-media caching, client prewarms) shares
/// <c>capacity</c> slots. A trailer someone is opening has its own lane, so it never waits
/// behind background work; it may also take a free background slot. A queued background
/// build that a viewer then asks for is promoted in place.
/// </summary>
internal sealed class BuildSlots
{
    private readonly object _sync = new();
    private readonly LinkedList<Ticket> _waiting = new();
    private int _capacity;
    private int _background;
    private int _playback;

    public BuildSlots(int capacity) => _capacity = Math.Max(1, capacity);

    private int PlaybackCapacity => Math.Max(2, _capacity);

    public int Waiting
    {
        get { lock (_sync) { return _waiting.Count; } }
    }

    public void SetCapacity(int capacity)
    {
        lock (_sync)
        {
            _capacity = Math.Max(1, capacity);
            Pump();
        }
    }

    /// <summary>Joins the queue. The ticket exists before the slot does so it can be promoted while waiting.</summary>
    public Ticket Enqueue(bool playback)
    {
        var ticket = new Ticket { Playback = playback };
        lock (_sync)
        {
            ticket.Node = _waiting.AddLast(ticket);
            Pump();
        }
        return ticket;
    }

    /// <summary>Completes when the ticket holds a slot. Cancelling leaves the queue; a slot already held stays held.</summary>
    public async Task WaitAsync(Ticket ticket, CancellationToken cancellationToken)
    {
        using var registration = cancellationToken.Register(() =>
        {
            lock (_sync)
            {
                if (ticket.Node is not null)
                {
                    _waiting.Remove(ticket.Node);
                    ticket.Node = null;
                    ticket.Granted.TrySetCanceled(cancellationToken);
                }
            }
        });
        await ticket.Granted.Task.ConfigureAwait(false);
    }

    public void Promote(Ticket ticket)
    {
        lock (_sync)
        {
            if (!ticket.Playback)
            {
                ticket.Playback = true;
                Pump();
            }
        }
    }

    public void Release(Ticket ticket)
    {
        lock (_sync)
        {
            if (ticket.Lane == Lane.None)
            {
                return;
            }
            if (ticket.Lane == Lane.Playback) { _playback--; } else { _background--; }
            ticket.Lane = Lane.None;
            Pump();
        }
    }

    private void Pump()
    {
        // Viewers first, in arrival order; then background, in arrival order.
        for (var pass = 0; pass < 2; pass++)
        {
            var node = _waiting.First;
            while (node is not null)
            {
                var next = node.Next;
                var ticket = node.Value;
                if (pass == 0 && ticket.Playback && _playback < PlaybackCapacity)
                {
                    _playback++;
                    Grant(node, Lane.Playback);
                }
                else if ((pass == 1 || ticket.Playback) && _background < _capacity)
                {
                    _background++;
                    Grant(node, Lane.Background);
                }
                node = next;
            }
        }
    }

    private void Grant(LinkedListNode<Ticket> node, Lane lane)
    {
        _waiting.Remove(node);
        node.Value.Node = null;
        node.Value.Lane = lane;
        node.Value.Granted.TrySetResult(true);
    }

    internal enum Lane { None, Background, Playback }

    internal sealed class Ticket
    {
        internal TaskCompletionSource<bool> Granted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal LinkedListNode<Ticket>? Node { get; set; }
        internal Lane Lane { get; set; }
        public bool Playback { get; internal set; }
        public bool Held => Lane != Lane.None;
    }
}
