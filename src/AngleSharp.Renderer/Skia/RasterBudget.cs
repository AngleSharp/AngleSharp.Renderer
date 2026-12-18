namespace AngleSharp.Renderer.Skia;

/// <summary>
/// Limits the memory of all rasters in the process kept to be drawn again (of SVGs and of filter
/// layers), dropping the least recently used ones. It only keeps the books: the rasters belong to
/// their images and layers and die with them, so a closed document's are never kept alive by being
/// in here.
/// </summary>
internal static class RasterBudget
{
    /// <summary>The size up to which a raster is worth keeping.</summary>
    public const long MaxRasterPixels = 2048L * 2048L;

    // Room for 8 rasters of the largest size, so a raster being added is never the one to go. When
    // a page needs more than this at once, its images are simply rendered again, which is as slow
    // as not caching them.
    public const long LimitBytes = 128L * 1024L * 1024L;

    private const long BytesPerPixel = 4L;

    private static readonly LinkedList<Ticket> s_tickets = [];

    /// <summary>
    /// The bytes of the rasters currently accounted for.
    /// </summary>
    public static long UsedBytes { get; private set; }

    /// <summary>
    /// Accounts for a new raster.
    /// </summary>
    /// <returns>
    /// The tickets of the rasters that have to go. The caller has to have them dropped (see
    /// <see cref="Drop"/>) without holding a lock of an owner: two owners evicting each other's
    /// rasters would deadlock.
    /// </returns>
    public static List<Ticket> Add(Ticket ticket)
    {
        var evicted = new List<Ticket>();

        lock (s_tickets)
        {
            s_tickets.AddLast(ticket.Node);
            UsedBytes += ticket.Bytes;

            if (UsedBytes > LimitBytes)
            {
                ForgetCollectedOwners();
            }

            while (UsedBytes > LimitBytes)
            {
                var oldest = s_tickets.First!.Value;
                Forget(oldest);
                evicted.Add(oldest);
            }
        }

        return evicted;
    }

    /// <summary>
    /// Has the owners drop the rasters that have to go.
    /// </summary>
    public static void Drop(List<Ticket> evicted)
    {
        foreach (var ticket in evicted)
        {
            if (ticket.Owner.TryGetTarget(out var owner))
            {
                owner.DropRaster(ticket);
            }
        }
    }

    /// <summary>
    /// Marks a raster as the most recently used one.
    /// </summary>
    public static void Touch(Ticket ticket)
    {
        lock (s_tickets)
        {
            if (ticket.Node.List is not null)
            {
                s_tickets.Remove(ticket.Node);
                s_tickets.AddLast(ticket.Node);
            }
        }
    }

    /// <summary>
    /// Stops accounting for a raster its owner dropped.
    /// </summary>
    public static void Remove(Ticket ticket)
    {
        lock (s_tickets)
        {
            if (ticket.Node.List is not null)
            {
                Forget(ticket);
            }
        }
    }

    /// <summary>
    /// The rasters of collected owners are gone already, and must not push out those still in use.
    /// </summary>
    private static void ForgetCollectedOwners()
    {
        for (var node = s_tickets.First; node is not null;)
        {
            var next = node.Next;

            if (!node.Value.Owner.TryGetTarget(out _))
            {
                Forget(node.Value);
            }

            node = next;
        }
    }

    private static void Forget(Ticket ticket)
    {
        s_tickets.Remove(ticket.Node);
        UsedBytes -= ticket.Bytes;
    }

    /// <summary>
    /// What keeps rasters.
    /// </summary>
    internal interface IOwner
    {
        /// <summary>Drops the raster of the ticket, if it still has it.</summary>
        void DropRaster(Ticket ticket);
    }

    /// <summary>
    /// The entry of one raster in the books.
    /// </summary>
    internal sealed class Ticket
    {
        public Ticket(IOwner owner, int width, int height)
        {
            Owner = new WeakReference<IOwner>(owner);
            Bytes = width * (long)height * BytesPerPixel;
            Node = new LinkedListNode<Ticket>(this);
        }

        public WeakReference<IOwner> Owner { get; }

        public long Bytes { get; }

        public LinkedListNode<Ticket> Node { get; }
    }
}
