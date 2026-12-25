using System.Globalization;
using System.IO.Compression;

namespace Cardsift.Scanning;

/// <summary>Reading PDF files: the text of each page, the other streams decoded, and the rest of the file raw.</summary>
/// <remarks>
/// <para>A PDF up to <see cref="PdfLimit"/> is read whole into a <see cref="LockedBuffer"/>, because its objects
/// point at each other all over the file. Its streams are decoded into more locked buffers (<see cref="LockedArena"/>),
/// with the same Deflate decompressor as ZIP files (design.md, section 5), and count against the same expansion limit;
/// streams used again, such as a form drawn on every page, count against a limit of their own.</para>
/// <para>Three passes, each with its own detection session:</para>
/// <list type="number">
/// <item>The file itself, raw, as before, with the compressed streams it can decode and the page contents blanked out (they're
/// read in the next two passes, and compressed bytes only give false positives). Findings have no <c>entry</c>.</item>
/// <item>Each page's text, rebuilt from its content stream, the forms it draws and its annotations' appearances (see
/// <see cref="PdfTextExtractor"/>). Findings have <c>entry</c> <c>page 3</c>; lines count in the rebuilt text.</item>
/// <item>Every other compressed stream, decoded and read like a ZIP entry (form field values in object streams,
/// metadata, attached files): <c>entry</c> <c>object 12</c>. Images, fonts and cross-reference streams are skipped.</item>
/// </list>
/// <para>An encrypted PDF that opens without a password is decrypted in place first (<see cref="PdfSecurity"/>); one
/// that needs a password is read raw only and listed as <c>encrypted</c>. A larger PDF, or one Windows won't lock memory
/// for, is read raw and listed as a container, as before.</para>
/// <para>A PDF in a ZIP or gzip file is copied into a locked buffer of its own and read the same way, its pages' and
/// streams' entries with the PDF's entry in front (<c>docs/a.pdf &gt; page 3</c>). A PDF inside a PDF is read raw.</para>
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

    // Whole pages, so it can be locked with the read buffer: room for the LZW decoder, then for the ASCII85 one.
    private const int PdfWorkSize = 24 << 10;

    // Spaces fed to the raw pass in place of the streams read in the other two: offsets stay those of the file.
    private static readonly byte[] Blank = CreateBlank();

    // How many annotations on one page have their appearance read; the rest are read in the third pass.
    private const int MaxAnnotationsPerPage = 2000;

    // The size of the file on disk when it's a PDF read whole into memory, otherwise null (see ReadSoFar).
    private long? _pdfLength;

    // Per file on disk: PDFs opened (more than one in an archive) and their pages read.
    private long _pdfsOpened;
    private long _pdfPages;

    // Per PDF: whether it was opened, its entry in an archive, the depth of that archive, and the page or stream read.
    private bool _pdfOpened;
    private string? _pdfName;
    private int _pdfDepth;
    private string? _pdfEntry;

    // While a PDF is read: a PDF in it (attached, or in a ZIP attached to it) is scanned raw.
    private bool _inPdf;
    private string? _pdfDamagedFirst;
    private readonly HashSet<string> _pdfDamaged = [];
    private string? _pdfUnsupportedFirst;
    private readonly HashSet<string> _pdfUnsupported = [];
    private string? _pdfContainerListed;

    // Decoded font maps: counted toward the expansion limit, but not as bytes scanned.
    private long _pdfCopied;

    // Per PDF: the content and forms decoded or copied so far, and whether reading one again was refused (see
    // PdfRepeated).
    private readonly HashSet<PdfStream> _pdfDecoded = new(ReferenceEqualityComparer.Instance);
    private bool _pdfRepeatsCut;

    // Per file on disk: the limit on repeats was reached.
    private bool _repeatsSpent;

    /// <summary>
    /// Bytes decoded or copied again, for streams used more than once (a form drawn on every page), by all the PDFs in
    /// the file on disk. They have a limit of their own, as large as the expansion limit: they hold nothing new, so
    /// past it they're left out and everything else is still read. Font maps are never among them: each is decoded once
    /// and kept while its PDF is read (see <see cref="PdfCMaps"/>). Exposed for tests.
    /// </summary>
    internal long PdfRepeated { get; private set; }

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

        /// <summary>Decoded before, and past the limit on repeats: nothing new is lost.</summary>
        Repeat,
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
            _pdfLength = length;
            if (!ReadPdfFile(file, null, 0, onEvent, pause, cancellation))
            {
                onEvent(FileEvent.NotScanned(null, NotScannedReason.ArchiveTooLarge));
            }

            return PdfResult(length);
        }
    }

    // The PDF on disk is the only one opened: one inside it is scanned raw.
    private FileScanResult PdfResult(long length) => new(FileOutcome.Scanned, length + _expanded - _pdfCopied,
        IsPdf: _pdfOpened, PdfPages: _pdfPages, ArchiveEntries: _entries, NestedArchives: _nestedOpened,
        NestedNotLocked: _nestedNotLocked);

    /// <summary>
    /// Reads the PDF entry <paramref name="name"/> (<see langword="null"/> in a gzip file on disk) whose first
    /// <paramref name="n"/> bytes are in the read buffer and the rest in <paramref name="data"/>, like a PDF on disk.
    /// Returns <see langword="null"/> when it's larger than <see cref="PdfLimit"/> or Windows won't lock memory for it:
    /// it's then listed as a container, what was read so far has been scanned raw, and the caller scans the rest raw.
    /// </summary>
    private EntryOutcome? ReadInnerPdf(Stream data, int n, string? name, int depth, Action<FileEvent> onEvent,
        ScanPause? pause, CancellationToken cancellation)
    {
        using var copy = new EntryCopy();
        CopyOutcome copied;
        bool damaged = false;
        try
        {
            copied = CopyEntry(data, n, PdfLimit, copy, pause, cancellation);
        }
        catch (InvalidDataException)
        {
            // Corrupt compressed data: the part before it is read, as for any other entry. A failed read may have
            // written past what was copied; that part of the locked buffer is cleared with the rest of it.
            copied = CopyOutcome.Copied;
            damaged = true;
        }
        catch (Exception ex) when (BelongsToFile(ex))
        {
            ScanPartRaw(copy.Data); // a disk read error, say: reported for the file, with what was read before it
            throw;
        }

        void ScanPartRaw(ArraySegment<byte> part)
        {
            FeedPdf(part, name, onEvent, pause, cancellation);
            _session.Complete(_findings);
            Emit(onEvent, name);
        }

        switch (copied)
        {
            case CopyOutcome.TooLarge:
                ScanPartRaw(copy.Data);
                return EntryOutcome.TooLarge;
            case CopyOutcome.NotLocked:
                _nestedNotLocked++;
                goto case CopyOutcome.OverLimit;
            case CopyOutcome.OverLimit:
                onEvent(FileEvent.NotScanned(name, NotScannedReason.Container));
                FeedPdf(copy.Data, name, onEvent, pause, cancellation);
                FeedPdf(_buffer.AsSpan(0, copy.Pending), name, onEvent, pause, cancellation);
                return null;
        }

        if (!ReadPdfFile(copy.Data, name, depth, onEvent, pause, cancellation))
        {
            return EntryOutcome.TooLarge;
        }

        return damaged ? EntryOutcome.Damaged : EntryOutcome.Read;
    }

    /// <summary>
    /// Reads the PDF in <paramref name="file"/>, a locked copy: <paramref name="name"/> is its entry in an archive, put
    /// in front of the entries of its pages and streams (<see langword="null"/> on disk), and <paramref name="depth"/>
    /// the depth of that archive, so a ZIP attached to it is opened only where one in the archive would be. Returns
    /// false when its streams expand past the expansion limit.
    /// </summary>
    private bool ReadPdfFile(ArraySegment<byte> file, string? name, int depth, Action<FileEvent> onEvent, ScanPause? pause,
        CancellationToken cancellation)
    {
        _pdfName = name;
        _pdfDepth = depth;
        _inPdf = true;
        _pdfOpened = true;
        _pdfDamaged.Clear();
        _pdfUnsupported.Clear();
        _pdfDecoded.Clear();
        _pdfRepeatsCut = false;
        _pdfDamagedFirst = _pdfUnsupportedFirst = _pdfContainerListed = null;
        bool fits = true;
        try
        {
            using var arenas = new PdfArenas(PdfTextExtractor.MaxFormDepth + 1, PdfContentLimit, CreateLockedBuffer);
            ReadPdfParts(file, arenas, onEvent, pause, cancellation);
        }
        catch (PdfTooLargeException)
        {
            fits = false;
        }
        finally
        {
            _pdfEntry = null;
            _inPdf = false;
            _pdfDecoded.Clear(); // it would keep the whole document in memory
        }

        ListPdfProblems(onEvent);
        if (_pdfRepeatsCut && fits)
        {
            onEvent(FileEvent.NotScanned(_pdfName, NotScannedReason.ArchiveTooLarge)); // this PDF; the archive goes on
        }

        if (_pdfOpened)
        {
            _pdfsOpened++;
        }

        return fits;
    }

    /// <summary>The entry of a page or stream of the PDF being read: <c>page 3</c>, or <c>docs/a.pdf &gt; page 3</c> in an archive.</summary>
    private string PdfPart(string part) => _pdfName is null ? part : $"{_pdfName} > {part}";

    private void ReadPdfParts(ArraySegment<byte> file, PdfArenas arenas, Action<FileEvent> onEvent, ScanPause? pause,
        CancellationToken cancellation)
    {
        PdfDocument doc;
        List<PdfPage> pages;
        HashSet<PdfStream> blanked; // read in the other two passes, so blanked out of the raw one
        bool needsPassword = false;
        try
        {
            doc = PdfDocument.Load(file, cancellation);
            if (doc.Encrypted)
            {
                using PdfSecurity? security = PdfSecurity.Open(doc, file);
                if (security is null)
                {
                    needsPassword = true;
                }
                else
                {
                    // In place, in the locked copy; the read buffer holds AES output on the way and is cleared after.
                    security.DecryptDocument(doc, file, _buffer, cancellation);
                }
            }

            if (needsPassword)
            {
                pages = [];
                blanked = [];
            }
            else
            {
                ReadObjectStreams(doc, file, arenas[0], onEvent, cancellation);
                pages = doc.Pages();
                blanked = StreamsReadDecoded(doc, pages);
            }
        }
        catch (Exception ex) when (ex is PdfTooLargeException || ParserFailed(ex))
        {
            // Nothing is lost to a file the parser can't make sense of, or to a bomb in its object streams: the whole
            // file is read raw, as cardsift 0.2.0 did.
            ScanPdfRaw(file, [], onEvent, pause, cancellation);
            _pdfOpened = false;
            if (ex is PdfTooLargeException)
            {
                throw;
            }

            onEvent(FileEvent.NotScanned(_pdfName, NotScannedReason.Damaged));
            return;
        }

        // Pass 1: the file raw, without what the other passes read.
        List<(int Start, int Length)> blanks = [.. doc.Streams.Where(blanked.Contains).Select(s => (s.Start, s.Length))];
        ScanPdfRaw(file, blanks, onEvent, pause, cancellation);
        if (needsPassword)
        {
            // Read raw only, outside the fallback above: a problem while reporting doesn't rescan it.
            onEvent(FileEvent.NotScanned(_pdfName, NotScannedReason.Encrypted));
            _pdfOpened = false; // listed as encrypted instead
            return;
        }

        // Pass 2: the text of each page. A stream that couldn't be decoded into locked memory isn't added to `read`, so
        // pass 3 reads it through the read buffer.
        var read = new HashSet<PdfStream>(ReferenceEqualityComparer.Instance);

        var fonts = new Dictionary<PdfDict, PdfFont>(ReferenceEqualityComparer.Instance);
        var maps = new PdfCMaps(s => DecodeFontMap(doc, file, s));
        void Checkpoint()
        {
            cancellation.ThrowIfCancellationRequested();
            pause?.WaitWhilePaused(cancellation);
        }

        var sink = new PdfTextSink(_buffer, n =>
        {
            _session.Feed(_buffer.AsSpan(0, n), _findings);
            Emit(onEvent, _pdfEntry);
            Checkpoint();
        });

        Memory<byte> DecodeForm(PdfStream form, int depth)
        {
            LockedArena arena = arenas[depth];
            arena.Truncate(0);
            PdfDecode outcome = DecodePdfStream(doc, file, form, arena);
            if (outcome == PdfDecode.Repeat)
            {
                return Memory<byte>.Empty;
            }

            if (outcome is PdfDecode.Ok or PdfDecode.Damaged)
            {
                read.Add(form);
            }

            return PdfContentOutcome(outcome, onEvent) ? arena.Data : Memory<byte>.Empty;
        }

        PdfFont Font(PdfDict dict)
        {
            if (!fonts.TryGetValue(dict, out PdfFont? f))
            {
                f = PdfFont.Load(doc, dict, maps);
                fonts[dict] = f;
            }

            return f;
        }

        var extractor = new PdfTextExtractor(doc, Font, sink, DecodeForm, Checkpoint);
        for (int i = 0; i < pages.Count; i++)
        {
            PdfPage page = pages[i];
            _pdfEntry = PdfPart("page " + (i + 1).ToString(CultureInfo.InvariantCulture));
            _session.Reset();
            _findings.Clear();
            sink.Reset();
            extractor.Reset();

            LockedArena content = arenas[0];
            content.Truncate(0);
            bool readable = true;
            var parts = new List<PdfStream>();
            foreach (PdfStream part in page.Contents)
            {
                PdfDecode outcome = DecodePdfStream(doc, file, part, content);
                if (outcome == PdfDecode.Repeat)
                {
                    continue; // read with another page; this page's other parts may be its own
                }

                // Parts of a page's content are one stream split anywhere (section 7.8.2); a line break between them
                // keeps the last token of one from running into the first of the next.
                readable &= PdfContentOutcome(outcome, onEvent)
                    && content.Reserve(1) == LockedArena.Growth.Ok;
                if (!readable)
                {
                    break;
                }

                content.Free.AsSpan()[0] = (byte)'\n';
                content.Commit(1);
                parts.Add(part);
            }

            readable &= parts.Count > 0 || page.Contents.Count == 0; // not when all of it was read with other pages
            if (readable)
            {
                read.UnionWith(parts);
                extractor.Run(content.Data.Span, page.Resources, PdfMatrix.Identity);
            }

            content.Truncate(0);
            bool annotations = ReadAnnotations(doc, page, extractor, sink, DecodeForm);
            sink.Flush();
            _session.Complete(_findings);
            Emit(onEvent, _pdfEntry);
            if (readable || annotations)
            {
                _pdfPages++;
            }

            cancellation.ThrowIfCancellationRequested();
            pause?.WaitWhilePaused(cancellation);
        }

        _pdfEntry = null;

        // Pass 3: the other streams left out of the raw pass, read like ZIP entries.
        foreach (PdfStream s in doc.Streams)
        {
            PdfFilter filter = doc.FilterOf(s.Dict);
            if (read.Contains(s) || !blanked.Contains(s) || filter == PdfFilter.Other || NotText(doc, s.Dict))
            {
                continue;
            }

            string name = PdfPart("object " + s.ObjectNumber.ToString(CultureInfo.InvariantCulture));
            using var input = new MemoryStream(file.Array!, file.Offset + s.Start, s.Length, writable: false);
            using Stream data = filter == PdfFilter.None ? input : OpenPdfStream(doc, file, s, filter);
            switch (ReadEntry(data, InflateRead, name, _pdfDepth, onEvent, pause, cancellation))
            {
                case EntryOutcome.Damaged:
                    _pdfDamagedFirst ??= name;
                    _pdfDamaged.Add(name);
                    break;
                case EntryOutcome.TooLarge:
                    throw new PdfTooLargeException();
                default:
                    break;
            }
        }
    }

    /// <summary>
    /// Object streams hold most objects in newer files, including the page tree. Their objects are parsed and the
    /// decoded data cleared again; the third pass reads them for card data. One that can't be decoded is listed.
    /// </summary>
    private void ReadObjectStreams(PdfDocument doc, ArraySegment<byte> file, LockedArena arena, Action<FileEvent> onEvent,
        CancellationToken cancellation)
    {
        bool listed = false;
        foreach (PdfStream s in doc.Streams)
        {
            if (doc.NameOf(s.Dict["Type"]) != "ObjStm")
            {
                continue;
            }

            arena.Truncate(0);
            PdfDecode outcome = DecodePdfStream(doc, file, s, arena);
            if (outcome is PdfDecode.Ok or PdfDecode.Damaged)
            {
                doc.AddObjectStream(arena.Data.Span, s); // a damaged one is listed by the third pass
            }
            else if (outcome == PdfDecode.Unsupported)
            {
                // Read in no pass: listed under its own entry.
                _pdfEntry = PdfPart("object " + s.ObjectNumber.ToString(CultureInfo.InvariantCulture));
                PdfContentOutcome(outcome, onEvent);
                _pdfEntry = null;
            }
            else
            {
                // Too large, or no locked memory for it: pass 3 still reads it through the read buffer, but the pages
                // and objects in it are missed, so the PDF is listed as not fully opened, once.
                if (outcome == PdfDecode.NotLocked)
                {
                    _nestedNotLocked++;
                }

                if (!listed)
                {
                    listed = true;
                    onEvent(FileEvent.NotScanned(_pdfName, NotScannedReason.Container));
                }
            }

            cancellation.ThrowIfCancellationRequested();
        }

        arena.Truncate(0);
    }

    /// <summary>
    /// The streams read decoded in the second and third passes, and so left out of the raw one: the compressed
    /// ones cardsift can decode, the pages' content, and forms and annotation appearances that aren't compressed in a way cardsift can't
    /// decode. A stream left out of the raw pass and not drawn on any page is read in the third pass.
    /// </summary>
    private static HashSet<PdfStream> StreamsReadDecoded(PdfDocument doc, List<PdfPage> pages)
    {
        bool Decoded(PdfStream s) => doc.FilterOf(s.Dict) switch
        {
            PdfFilter.None => doc.NameOf(s.Dict["Subtype"]) == "Form",
            PdfFilter.Other => false,
            _ => true,
        };

        var blanked = new HashSet<PdfStream>(doc.Streams.Where(Decoded), ReferenceEqualityComparer.Instance);
        foreach (PdfPage page in pages)
        {
            blanked.UnionWith(page.Contents);
            blanked.UnionWith(Appearances(doc, page).Where(s => doc.FilterOf(s.Dict) != PdfFilter.Other));
        }

        return blanked;
    }

    /// <summary>A bug in cardsift's PDF parser, or a file it doesn't expect, rather than a problem reading the file.</summary>
    private static bool ParserFailed(Exception ex) =>
        ex is InvalidDataException or IndexOutOfRangeException or ArgumentException or InvalidCastException
            or NullReferenceException or OverflowException or KeyNotFoundException or InvalidOperationException
            or System.Security.Cryptography.CryptographicException;

    /// <summary>
    /// Reads the appearance of each annotation on the page (filled-in form fields, comments) as page text; returns
    /// whether any was read.
    /// </summary>
    private static bool ReadAnnotations(PdfDocument doc, PdfPage page, PdfTextExtractor extractor, PdfTextSink sink,
        Func<PdfStream, int, Memory<byte>> decode)
    {
        bool any = false;
        foreach (PdfStream s in Appearances(doc, page))
        {
            if (!extractor.CountForm())
            {
                break; // the rest are read in the third pass
            }

            Memory<byte> content = decode(s, 1);
            if (content.IsEmpty)
            {
                continue;
            }

            sink.NewLine();
            extractor.NewPart();
            extractor.Run(content.Span, doc.Dict(s.Dict["Resources"]), PdfMatrix.Identity, 1);
            any = true;
        }

        return any;
    }

    /// <summary>
    /// The normal appearances of the page's first <see cref="MaxAnnotationsPerPage"/> annotations, each once, however
    /// often the page lists it: one per annotation, or one per state, such as a check box's on and off.
    /// </summary>
    private static List<PdfStream> Appearances(PdfDocument doc, PdfPage page)
    {
        var found = new List<PdfStream>();
        if (doc.Resolve(page.Dict["Annots"]) is not PdfArray annots)
        {
            return found;
        }

        var seen = new HashSet<PdfStream>(ReferenceEqualityComparer.Instance);
        void Add(PdfValue? v)
        {
            if (doc.Resolve(v) is PdfStream s && seen.Add(s))
            {
                found.Add(s);
            }
        }

        for (int i = 0; i < Math.Min(annots.Items.Count, MaxAnnotationsPerPage); i++)
        {
            switch (doc.Resolve(doc.Dict(doc.Dict(annots.Items[i])?["AP"])?["N"]))
            {
                case PdfStream s:
                    Add(s);
                    break;
                case PdfDict states:
                    foreach (PdfValue v in states.Items.Values)
                    {
                        Add(v);
                    }

                    break;
            }
        }

        return found;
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

            FeedPdf(file.AsSpan(pos, Math.Max(start - pos, 0)), _pdfName, onEvent, pause, cancellation);
            for (int left = end - Math.Max(start, pos); left > 0; left -= Blank.Length)
            {
                FeedPdf(Blank.AsSpan(0, Math.Min(left, Blank.Length)), _pdfName, onEvent, pause, cancellation);
            }

            pos = end;
        }

        FeedPdf(file.AsSpan(pos), _pdfName, onEvent, pause, cancellation);
        _session.Complete(_findings);
        Emit(onEvent, _pdfName);
    }

    private void FeedPdf(ReadOnlySpan<byte> data, string? entry, Action<FileEvent> onEvent, ScanPause? pause, CancellationToken cancellation)
    {
        for (int i = 0; i < data.Length; i += BufferSize)
        {
            _session.Feed(data.Slice(i, Math.Min(BufferSize, data.Length - i)), _findings);
            Emit(onEvent, entry);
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
                _pdfDamaged.Add(_pdfEntry ?? "");
                return true;
            case PdfDecode.Unsupported:
                _pdfUnsupportedFirst ??= _pdfEntry;
                _pdfUnsupported.Add(_pdfEntry ?? "");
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
    /// Pages and streams with damaged content, and pages compressed in a way cardsift can't decode, each listed once per
    /// PDF with the number of pages or streams, like ZIP entries in an unsupported method.
    /// </summary>
    private void ListPdfProblems(Action<FileEvent> onEvent)
    {
        if (_pdfUnsupported.Count > 0)
        {
            onEvent(FileEvent.NotScanned(_pdfUnsupportedFirst, NotScannedReason.UnsupportedCompression, _pdfUnsupported.Count));
        }

        if (_pdfDamaged.Count > 0)
        {
            onEvent(FileEvent.NotScanned(_pdfDamagedFirst, NotScannedReason.Damaged, _pdfDamaged.Count));
        }
    }

    /// <summary>
    /// Decodes a stream and adds it to <paramref name="arena"/>. The first time, what it decompresses to counts toward
    /// the expansion limit; an uncompressed one doesn't, because it was counted as part of the PDF and streams don't
    /// overlap. After that it counts toward the limit on repeats, and past it nothing is added.
    /// </summary>
    private PdfDecode DecodePdfStream(PdfDocument doc, ArraySegment<byte> file, PdfStream s, LockedArena arena)
    {
        bool repeat = !_pdfDecoded.Add(s);
        if (repeat && !CountRepeat(s.Length))
        {
            return PdfDecode.Repeat;
        }

        PdfFilter filter = doc.FilterOf(s.Dict);
        switch (filter)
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
            case PdfFilter.Other:
                return PdfDecode.Unsupported;
            default:
            {
                int start = arena.Length;
                PdfDecode outcome = Decode(OpenPdfStream(doc, file, s, filter, zlib: true), arena, repeat);
                if (outcome == PdfDecode.Damaged && arena.Length == start && filter is PdfFilter.Flate or PdfFilter.Ascii85Flate)
                {
                    // Some programs leave out the zlib header.
                    outcome = Decode(OpenPdfStream(doc, file, s, filter, zlib: false), arena, repeat);
                }

                if (outcome == PdfDecode.Repeat)
                {
                    arena.Truncate(start); // all of it or nothing: part of a form could end in part of a number
                }

                return outcome;
            }
        }
    }

    /// <summary>Adds what <paramref name="data"/> decodes to, and disposes it.</summary>
    private PdfDecode Decode(Stream data, LockedArena arena, bool repeat)
    {
        using Stream source = data;
        try
        {
            while (true)
            {
                int room = Math.Min(InflateRead, PdfContentLimit - arena.Length);
                if (room == 0)
                {
                    Span<byte> probe = stackalloc byte[1];
                    int more = source.Read(probe);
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
                int n = source.Read(free.Array!, free.Offset, room);
                if (n == 0)
                {
                    return PdfDecode.Ok;
                }

                if (repeat ? !CountRepeat(n) : _expanded + n > _budget)
                {
                    free.AsSpan(0, n).Clear();
                    return repeat ? PdfDecode.Repeat : throw new PdfTooLargeException();
                }

                _expanded += repeat ? 0 : n;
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
    /// Decodes a font map (a CMap) into ordinary memory; <see langword="null"/> when it can't be decoded or is larger
    /// than <see cref="PdfCMap.MaxSize"/>. Every copy but the one returned (which the caller clears) is cleared: a
    /// damaged file could point it at other data.
    /// </summary>
    /// <remarks>
    /// <see cref="PdfCMaps"/> calls this once per stream, so what it decompresses to counts toward the expansion limit and
    /// nothing counts toward the one on repeats. The streams <see cref="DecodePdfStream"/> remembers don't matter here: a
    /// stream that's both a font map and a page's content is read once as each, and neither refuses the other.
    /// </remarks>
    private byte[]? DecodeFontMap(PdfDocument doc, ArraySegment<byte> file, PdfStream s)
    {
        PdfFilter filter = doc.FilterOf(s.Dict);
        switch (filter)
        {
            case PdfFilter.None:
                if (s.Length > PdfCMap.MaxSize)
                {
                    return null;
                }

                return file.AsSpan(s.Start, s.Length).ToArray();
            case PdfFilter.Other:
                return null;
        }

        byte[] buffer = new byte[Math.Min(InflateChunk, PdfCMap.MaxSize)];
        int length = 0;
        try
        {
            using Stream data = OpenPdfStream(doc, file, s, filter);
            while (true)
            {
                if (length == buffer.Length)
                {
                    if (buffer.Length >= PdfCMap.MaxSize)
                    {
                        Span<byte> probe = stackalloc byte[1];
                        int more = data.Read(probe);
                        probe.Clear();
                        if (more > 0)
                        {
                            return null;
                        }

                        break;
                    }

                    byte[] larger = new byte[Math.Min(buffer.Length * 2, PdfCMap.MaxSize)];
                    buffer.AsSpan().CopyTo(larger);
                    Array.Clear(buffer);
                    buffer = larger;
                }

                int n = data.Read(buffer, length, buffer.Length - length);
                if (n == 0)
                {
                    break;
                }

                length += n;
                CountExpanded(n);
            }

            return buffer.AsSpan(0, length).ToArray();
        }
        catch (InvalidDataException)
        {
            return null;
        }
        finally
        {
            Array.Clear(buffer);
        }
    }

    /// <summary>
    /// Counts bytes read again toward the limit on repeats; false past it, and from then on for every PDF in the file
    /// on disk, so the work stays in proportion to its size however many PDFs it holds.
    /// </summary>
    private bool CountRepeat(long n)
    {
        if (PdfRepeated + n > _budget || _repeatsSpent)
        {
            _repeatsSpent = true;
            _pdfRepeatsCut = true;
            return false;
        }

        PdfRepeated += n;
        return true;
    }

    /// <summary>Counts decoded font maps toward the expansion limit, but not as bytes scanned; past it, reading the PDF stops.</summary>
    private void CountExpanded(long n)
    {
        if (_expanded + n > _budget)
        {
            throw new PdfTooLargeException();
        }

        _expanded += n;
        _pdfCopied += n;
    }

    /// <summary>
    /// A stream that decodes <paramref name="s"/>. Flate data is taken to have a zlib header or not as
    /// <paramref name="zlib"/> says, or else as its first bytes do: some programs leave the header out. The decoders
    /// share one piece of work memory, so only one stream may be open at a time.
    /// </summary>
    private Stream OpenPdfStream(PdfDocument doc, ArraySegment<byte> file, PdfStream s, PdfFilter filter, bool? zlib = null)
    {
        ArraySegment<byte> encoded = file.Slice(s.Start, s.Length);
        bool ascii85 = filter is PdfFilter.Ascii85 or PdfFilter.Ascii85Flate or PdfFilter.Ascii85Lzw;
        Stream Input() => ascii85
            ? new PdfAscii85Stream(encoded, _pdfWork.Slice(PdfLzwStream.WorkSize, PdfAscii85Stream.WorkSize))
            : new MemoryStream(encoded.Array!, encoded.Offset, encoded.Count, writable: false);

        switch (filter)
        {
            case PdfFilter.Flate or PdfFilter.Ascii85Flate:
                if (zlib is null)
                {
                    using Stream start = Input();
                    Span<byte> header = stackalloc byte[2];
                    zlib = StartsWithZlibHeader(start, header);
                }

                return zlib.Value
                    ? new ZLibStream(Input(), CompressionMode.Decompress)
                    : new DeflateStream(Input(), CompressionMode.Decompress);
            case PdfFilter.Lzw or PdfFilter.Ascii85Lzw:
                return new PdfLzwStream(Input(), doc.EarlyChange(s.Dict), _pdfWork[..PdfLzwStream.WorkSize]);
            default:
                return Input();
        }
    }

    private static bool StartsWithZlibHeader(Stream data, Span<byte> header)
    {
        try
        {
            return data.Read(header) == header.Length && HasZlibHeader(header);
        }
        catch (InvalidDataException)
        {
            return false; // damaged from the start: reading it says so again
        }
    }

    /// <summary>Whether <paramref name="data"/> starts with a zlib header (RFC 1950): Deflate, and a valid check value.</summary>
    private static bool HasZlibHeader(ReadOnlySpan<byte> data) =>
        data.Length >= 2 && (data[0] & 0x0F) == 8 && data[0] >> 4 <= 7 && ((data[0] << 8) | data[1]) % 31 == 0;

    private static byte[] CreateBlank()
    {
        byte[] b = new byte[64 << 10];
        b.AsSpan().Fill((byte)' ');
        return b;
    }

    /// <summary>One locked buffer for decoded content at each form depth, all cleared and freed together.</summary>
    private sealed class PdfArenas : IDisposable
    {
        private readonly LockedArena[] _arenas;

        public PdfArenas(int count, int limit, Func<int, LockedBuffer?> create)
        {
            _arenas = new LockedArena[count];
            for (int i = 0; i < count; i++)
            {
                _arenas[i] = new LockedArena(limit, create); // takes no memory until used
            }
        }

        public LockedArena this[int depth] => _arenas[depth];

        public void Dispose()
        {
            foreach (LockedArena a in _arenas)
            {
                a.Dispose();
            }
        }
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
