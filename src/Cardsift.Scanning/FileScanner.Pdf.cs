using System.Globalization;
using System.IO.Compression;

namespace Cardsift.Scanning;

/// <summary>Reading PDF files: the text of each page, the other streams decoded, and the rest of the file raw.</summary>
/// <remarks>
/// <para>A PDF up to <see cref="PdfLimit"/> is read whole into a <see cref="LockedBuffer"/>, because its objects
/// point at each other all over the file. Its streams are decoded into more locked buffers (<see cref="LockedArena"/>),
/// with the same Deflate decompressor as ZIP files (design.md, section 5), and count against the same expansion limit.
/// </para>
/// <para>Three passes, each with its own detection session:</para>
/// <list type="number">
/// <item>The file itself, raw, as before, with the Flate-compressed streams and the page contents blanked out (they're
/// read in the next two passes, and compressed bytes only give false positives). Findings have no <c>entry</c>.</item>
/// <item>Each page's text, rebuilt from its content stream, the forms it draws and its annotations' appearances (see
/// <see cref="PdfTextExtractor"/>). Findings have <c>entry</c> <c>page 3</c>; lines count in the rebuilt text.</item>
/// <item>Every other Flate-compressed stream, decoded and read like a ZIP entry (form field values in object streams,
/// metadata, attached files): <c>entry</c> <c>object 12</c>. Images, fonts and cross-reference streams are skipped.</item>
/// </list>
/// <para>An encrypted PDF is read raw only and listed as <c>encrypted</c>. A larger PDF, or one Windows won't lock memory
/// for, is read raw and listed as a container, as before.</para>
/// </remarks>
internal sealed partial class FileScanner
{
    /// <summary>The largest PDF whose pages are read.</summary>
    internal const int MaxPdf = 64 << 20;

    /// <summary>The largest decoded content stream (a page's, or a form's) that's read.</summary>
    internal const int MaxPdfContent = 64 << 20;

    private const int InflateChunk = 64 << 10;

    // Decompressed in small reads: when the data turns out corrupt, .NET throws away what the failing read produced.
    private const int InflateRead = 4 << 10;

    // Spaces fed to the raw pass in place of the streams read in the other two: offsets stay those of the file.
    private static readonly byte[] Blank = CreateBlank();

    private long _pdfPages;
    private bool _pdfOpened;
    private string? _pdfEntry;
    private string? _pdfDamagedFirst;
    private int _pdfDamaged;
    private string? _pdfUnsupportedFirst;
    private int _pdfUnsupported;
    private string? _pdfContainerListed;

    /// <summary>Test hook: a smaller size limit for PDFs whose pages are read.</summary>
    internal int PdfLimit { get; init; } = MaxPdf;

    /// <summary>Test hook: a smaller size limit for a decoded content stream.</summary>
    internal int PdfContentLimit { get; init; } = MaxPdfContent;

    private enum PdfDecode
    {
        Ok,

        /// <summary>Corrupt compressed data; what came before is kept.</summary>
        Damaged,
        Unsupported,
        TooLarge,
        NotLocked,
    }

    /// <summary>
    /// Reads the PDF in <paramref name="stream"/>; <see langword="null"/>, before reading anything, when Windows won't
    /// lock memory for it.
    /// </summary>
    private FileScanResult? ReadPdf(Stream stream, Action<FileEvent> onEvent, ScanPause? pause, CancellationToken cancellation,
        ref int used)
    {
        int length = (int)stream.Length;
        LockedBuffer? copy = CreateLockedBuffer(Math.Max(length, 1));
        if (copy is null)
        {
            return null;
        }

        used = _buffer.Count; // the decompressor and the text can fill all of it
        using (copy)
        {
            ArraySegment<byte> file = copy.Segment[..length];
            stream.Position = 0;
            stream.ReadExactly(file);
            StartArchive(length);
            _pdfPages = 0;
            _pdfOpened = true;
            _pdfDamaged = 0;
            _pdfUnsupported = 0;
            _pdfDamagedFirst = _pdfUnsupportedFirst = _pdfContainerListed = null;

            var arenas = new LockedArena[PdfTextExtractor.MaxFormDepth + 1];
            try
            {
                for (int i = 0; i < arenas.Length; i++)
                {
                    arenas[i] = new LockedArena(PdfContentLimit, CreateLockedBuffer);
                }

                ReadPdfParts(file, arenas, onEvent, pause, cancellation);
            }
            catch (PdfTooLargeException)
            {
                onEvent(FileEvent.NotScanned(null, NotScannedReason.ArchiveTooLarge));
            }
            finally
            {
                foreach (LockedArena? a in arenas)
                {
                    a?.Dispose();
                }

                _pdfEntry = null;
            }

            ListPdfProblems(onEvent);
            return new FileScanResult(FileOutcome.Scanned, length + _expanded, IsPdf: _pdfOpened, PdfPages: _pdfPages,
                ArchiveEntries: _entries, NestedArchives: _nestedOpened, NestedNotLocked: _nestedNotLocked);
        }
    }

    private void ReadPdfParts(ArraySegment<byte> file, LockedArena[] arenas, Action<FileEvent> onEvent, ScanPause? pause,
        CancellationToken cancellation)
    {
        PdfDocument doc = PdfDocument.Load(file, cancellation);
        if (doc.Encrypted)
        {
            ScanPdfRaw(file, [], onEvent, pause, cancellation);
            onEvent(FileEvent.NotScanned(null, NotScannedReason.Encrypted));
            _pdfOpened = false; // listed as encrypted instead
            return;
        }

        // Object streams hold most objects in newer files, including the page tree. Their objects are parsed and the
        // decoded data cleared again; the third pass reads them for card data.
        foreach (PdfStream s in doc.Streams)
        {
            if (doc.NameOf(s.Dict["Type"]) == "ObjStm")
            {
                arenas[0].Truncate(0);
                if (DecodePdfStream(doc, file, s, arenas[0]) is PdfDecode.Ok or PdfDecode.Damaged)
                {
                    doc.AddObjectStream(arenas[0].Data.Span, s);
                }

                cancellation.ThrowIfCancellationRequested();
            }
        }

        List<PdfPage> pages = doc.Pages();
        var read = new HashSet<PdfStream>(ReferenceEqualityComparer.Instance); // read as page text
        foreach (PdfPage page in pages)
        {
            read.UnionWith(page.Contents);
        }

        // Pass 1: the file raw, without what the other passes read.
        var blanks = new List<(int Start, int Length)>();
        foreach (PdfStream s in doc.Streams)
        {
            if (doc.FilterOf(s.Dict) == PdfFilter.Flate || read.Contains(s))
            {
                blanks.Add((s.Start, s.Length));
            }
        }

        ScanPdfRaw(file, blanks, onEvent, pause, cancellation);

        // Pass 2: the text of each page.
        var fonts = new Dictionary<PdfDict, PdfFont>(ReferenceEqualityComparer.Instance);
        var sink = new PdfTextSink(_buffer, n =>
        {
            _session.Feed(_buffer.AsSpan(0, n), _findings);
            Emit(onEvent, _pdfEntry);
            cancellation.ThrowIfCancellationRequested();
            pause?.WaitWhilePaused(cancellation);
        });

        Memory<byte> DecodeForm(PdfStream form, int depth)
        {
            read.Add(form);
            LockedArena arena = arenas[depth];
            arena.Truncate(0);
            return PdfContentOutcome(DecodePdfStream(doc, file, form, arena), onEvent) ? arena.Data : Memory<byte>.Empty;
        }

        PdfFont Font(PdfDict dict)
        {
            if (!fonts.TryGetValue(dict, out PdfFont? f))
            {
                f = PdfFont.Load(doc, dict, s => DecodeSmall(doc, file, s));
                fonts[dict] = f;
            }

            return f;
        }

        var extractor = new PdfTextExtractor(doc, Font, sink, DecodeForm);
        for (int i = 0; i < pages.Count; i++)
        {
            PdfPage page = pages[i];
            _pdfEntry = "page " + (i + 1).ToString(CultureInfo.InvariantCulture);
            _session.Reset();
            _findings.Clear();
            sink.Reset();
            extractor.Reset();

            LockedArena content = arenas[0];
            content.Truncate(0);
            bool readable = true;
            foreach (PdfStream part in page.Contents)
            {
                // Parts of a page's content are one stream split anywhere (section 7.8.2); a line break between them
                // keeps the last token of one from running into the first of the next.
                readable &= PdfContentOutcome(DecodePdfStream(doc, file, part, content), onEvent)
                    && content.Reserve(1) == LockedArena.Growth.Ok;
                if (!readable)
                {
                    break;
                }

                content.Free.AsSpan()[0] = (byte)'\n';
                content.Commit(1);
            }

            if (readable)
            {
                extractor.Run(content.Data.Span, page.Resources, PdfMatrix.Identity);
            }

            content.Truncate(0);
            ReadAnnotations(doc, page, extractor, sink, DecodeForm);
            sink.Flush();
            _session.Complete(_findings);
            Emit(onEvent, _pdfEntry);
            _pdfPages++;
            cancellation.ThrowIfCancellationRequested();
            pause?.WaitWhilePaused(cancellation);
        }

        _pdfEntry = null;

        // Pass 3: the other compressed streams, read like ZIP entries.
        foreach (PdfStream s in doc.Streams)
        {
            if (read.Contains(s) || doc.FilterOf(s.Dict) != PdfFilter.Flate || NotText(doc, s.Dict))
            {
                continue;
            }

            string name = "object " + s.ObjectNumber.ToString(CultureInfo.InvariantCulture);
            using var input = new MemoryStream(file.Array!, file.Offset + s.Start, s.Length, writable: false);
            using var data = new ZLibStream(input, CompressionMode.Decompress);
            switch (ReadEntry(data, name, 0, 0, onEvent, pause, cancellation))
            {
                case EntryOutcome.Damaged:
                    _pdfDamagedFirst ??= name;
                    _pdfDamaged++;
                    break;
                case EntryOutcome.TooLarge:
                    throw new PdfTooLargeException();
                default:
                    break;
            }
        }
    }

    /// <summary>Reads the appearance of each annotation on the page (filled-in form fields, comments) as page text.</summary>
    private static void ReadAnnotations(PdfDocument doc, PdfPage page, PdfTextExtractor extractor, PdfTextSink sink,
        Func<PdfStream, int, Memory<byte>> decode)
    {
        if (doc.Resolve(page.Dict["Annots"]) is not PdfArray annots)
        {
            return;
        }

        foreach (PdfValue item in annots.Items)
        {
            PdfValue? normal = doc.Dict(doc.Dict(item)?["AP"])?["N"];
            var appearances = new List<PdfStream>();
            switch (doc.Resolve(normal))
            {
                case PdfStream s:
                    appearances.Add(s);
                    break;
                case PdfDict states: // one appearance per state, such as a check box's on and off
                    foreach (PdfValue v in states.Items.Values)
                    {
                        if (doc.Resolve(v) is PdfStream state)
                        {
                            appearances.Add(state);
                        }
                    }

                    break;
            }

            foreach (PdfStream s in appearances)
            {
                Memory<byte> content = decode(s, 1);
                if (content.IsEmpty)
                {
                    continue;
                }

                sink.NewLine();
                extractor.Reset();
                extractor.Run(content.Span, doc.Dict(s.Dict["Resources"]), PdfMatrix.Identity, 1);
            }
        }
    }

    /// <summary>Streams that hold no text: images, fonts and cross-reference data.</summary>
    private static bool NotText(PdfDocument doc, PdfDict d) =>
        doc.NameOf(d["Type"]) == "XRef" || doc.NameOf(d["Subtype"]) is "Image" or "Type1C" or "CIDFontType0C" or "OpenType"
        || d.Items.ContainsKey("Length1") || d.Items.ContainsKey("Length2") || d.Items.ContainsKey("Length3");

    /// <summary>The raw pass, with each range in <paramref name="blanks"/> (in file order) fed as spaces.</summary>
    private void ScanPdfRaw(ArraySegment<byte> file, List<(int Start, int Length)> blanks, Action<FileEvent> onEvent,
        ScanPause? pause, CancellationToken cancellation)
    {
        _session.Reset();
        _findings.Clear();
        int pos = 0;
        foreach ((int start, int length) in blanks)
        {
            int end = start + length;
            if (end <= pos)
            {
                continue;
            }

            FeedPdf(file.AsSpan(pos, Math.Max(start - pos, 0)), onEvent, pause, cancellation);
            for (int left = end - Math.Max(start, pos); left > 0; left -= Blank.Length)
            {
                FeedPdf(Blank.AsSpan(0, Math.Min(left, Blank.Length)), onEvent, pause, cancellation);
            }

            pos = end;
        }

        FeedPdf(file.AsSpan(pos), onEvent, pause, cancellation);
        _session.Complete(_findings);
        Emit(onEvent, null);
    }

    private void FeedPdf(ReadOnlySpan<byte> data, Action<FileEvent> onEvent, ScanPause? pause, CancellationToken cancellation)
    {
        for (int i = 0; i < data.Length; i += BufferSize)
        {
            _session.Feed(data.Slice(i, Math.Min(BufferSize, data.Length - i)), _findings);
            Emit(onEvent, null);
            cancellation.ThrowIfCancellationRequested();
            pause?.WaitWhilePaused(cancellation);
        }
    }

    /// <summary>
    /// Notes a content stream that couldn't be read for the current page and returns whether what was decoded can be
    /// read (all of it, or the start of a damaged stream).
    /// </summary>
    private bool PdfContentOutcome(PdfDecode outcome, Action<FileEvent> onEvent)
    {
        switch (outcome)
        {
            case PdfDecode.Ok:
                return true;
            case PdfDecode.Damaged:
                _pdfDamagedFirst ??= _pdfEntry;
                _pdfDamaged++;
                return true;
            case PdfDecode.Unsupported:
                _pdfUnsupportedFirst ??= _pdfEntry;
                _pdfUnsupported++;
                return false;
            case PdfDecode.NotLocked:
                _nestedNotLocked++;
                goto default;
            default:
                // Too large, or no locked memory for it: listed like an archive that isn't opened, once per page.
                if (_pdfContainerListed != _pdfEntry)
                {
                    _pdfContainerListed = _pdfEntry;
                    onEvent(FileEvent.NotScanned(_pdfEntry, NotScannedReason.Container));
                }

                return false;
        }
    }

    /// <summary>
    /// Pages with damaged content and streams that failed to decompress, and pages compressed in a way cardsift can't
    /// decode, each listed once per PDF with the number of them, like ZIP entries in an unsupported method.
    /// </summary>
    private void ListPdfProblems(Action<FileEvent> onEvent)
    {
        if (_pdfUnsupported > 0)
        {
            onEvent(FileEvent.NotScanned(_pdfUnsupportedFirst, NotScannedReason.UnsupportedCompression, _pdfUnsupported));
        }

        if (_pdfDamaged > 0)
        {
            onEvent(FileEvent.NotScanned(_pdfDamagedFirst, NotScannedReason.Damaged, _pdfDamaged));
        }
    }

    /// <summary>Decodes a stream and adds it to <paramref name="arena"/>.</summary>
    private PdfDecode DecodePdfStream(PdfDocument doc, ArraySegment<byte> file, PdfStream s, LockedArena arena)
    {
        switch (doc.FilterOf(s.Dict))
        {
            case PdfFilter.None:
                switch (arena.Reserve(s.Length))
                {
                    case LockedArena.Growth.TooLarge:
                        return PdfDecode.TooLarge;
                    case LockedArena.Growth.NotLocked:
                        return PdfDecode.NotLocked;
                }

                file.AsSpan(s.Start, s.Length).CopyTo(arena.Free);
                arena.Commit(s.Length);
                return PdfDecode.Ok;
            case PdfFilter.Flate:
            {
                int start = arena.Length;
                PdfDecode outcome = Inflate(file, s, arena, raw: false);
                if (outcome == PdfDecode.Damaged && arena.Length == start)
                {
                    outcome = Inflate(file, s, arena, raw: true); // some programs leave out the zlib header
                }

                return outcome;
            }

            default:
                return PdfDecode.Unsupported;
        }
    }

    private PdfDecode Inflate(ArraySegment<byte> file, PdfStream s, LockedArena arena, bool raw)
    {
        using var input = new MemoryStream(file.Array!, file.Offset + s.Start, s.Length, writable: false);
        using Stream data = raw ? new DeflateStream(input, CompressionMode.Decompress) : new ZLibStream(input, CompressionMode.Decompress);
        try
        {
            while (true)
            {
                int room = Math.Min(InflateRead, PdfContentLimit - arena.Length);
                if (room == 0)
                {
                    Span<byte> probe = stackalloc byte[1];
                    int more = data.Read(probe);
                    probe.Clear();
                    return more == 0 ? PdfDecode.Ok : PdfDecode.TooLarge;
                }

                switch (arena.Reserve(room))
                {
                    case LockedArena.Growth.TooLarge:
                        return PdfDecode.TooLarge;
                    case LockedArena.Growth.NotLocked:
                        return PdfDecode.NotLocked;
                }

                ArraySegment<byte> free = arena.Free;
                int n = data.Read(free.Array!, free.Offset, room);
                if (n == 0)
                {
                    return PdfDecode.Ok;
                }

                if (_expanded + n > _budget)
                {
                    free.AsSpan(0, n).Clear();
                    throw new PdfTooLargeException();
                }

                _expanded += n;
                arena.Commit(n);
            }
        }
        catch (InvalidDataException)
        {
            arena.Free.AsSpan(0, Math.Min(arena.Free.Count, InflateRead)).Clear(); // a failed read may have written part of it
            return PdfDecode.Damaged;
        }
    }

    /// <summary>
    /// Decodes a small stream that holds no card data, such as a CMap, into ordinary memory; <see langword="null"/> when
    /// it can't be decoded or is larger than <see cref="PdfFont.MaxCMap"/>.
    /// </summary>
    private static byte[]? DecodeSmall(PdfDocument doc, ArraySegment<byte> file, PdfStream s)
    {
        switch (doc.FilterOf(s.Dict))
        {
            case PdfFilter.None:
                return s.Length <= PdfFont.MaxCMap ? file.AsSpan(s.Start, s.Length).ToArray() : null;
            case PdfFilter.Flate:
                try
                {
                    using var input = new MemoryStream(file.Array!, file.Offset + s.Start, s.Length, writable: false);
                    using var data = new ZLibStream(input, CompressionMode.Decompress);
                    using var output = new MemoryStream();
                    byte[] chunk = new byte[InflateChunk];
                    int n;
                    while ((n = data.Read(chunk)) > 0)
                    {
                        if (output.Length + n > PdfFont.MaxCMap)
                        {
                            return null;
                        }

                        output.Write(chunk, 0, n);
                    }

                    return output.ToArray();
                }
                catch (InvalidDataException)
                {
                    return null;
                }

            default:
                return null;
        }
    }

    private static byte[] CreateBlank()
    {
        byte[] b = new byte[64 << 10];
        b.AsSpan().Fill((byte)' ');
        return b;
    }

    /// <summary>The PDF's streams expand past the expansion limit: a ZIP bomb in PDF form. Reading stops.</summary>
    private sealed class PdfTooLargeException : Exception
    {
        public PdfTooLargeException()
        {
        }

        public PdfTooLargeException(string message)
            : base(message)
        {
        }

        public PdfTooLargeException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }
}
