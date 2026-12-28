using System.Globalization;
using System.IO.Compression;
using Cardsift.Detection;
using Cardsift.Pdf;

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

    /// <summary>
    /// Bytes decoded or copied again, for streams used more than once (a form drawn on every page), by all the PDFs in
    /// the file on disk. They have a limit of their own, as large as the expansion limit: they hold nothing new, so
    /// past it they're left out and everything else is still read. Font maps are never among them: each is decoded once
    /// and kept while its PDF is read (see <see cref="PdfCMaps"/>). Exposed for tests.
    /// </summary>
    internal long PdfRepeated => _lastTotals?.PdfRepeated.Used ?? 0;

    /// <summary>Test hook: a smaller size limit for PDFs whose pages are read.</summary>
    internal int PdfLimit { get; init; } = MaxPdf;

    /// <summary>Test hook: a smaller size limit for a decoded content stream.</summary>
    internal int PdfContentLimit { get; init; } = MaxPdfContent;

    /// <summary>
    /// Reads the PDF in <paramref name="stream"/>; <see langword="null"/>, before reading anything, when Windows won't
    /// lock memory for it.
    /// </summary>
    private FileScanResult? ReadPdf(Stream stream, ScanContext context, ref int used)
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
            ArchiveTotals totals = StartArchive(length);
            var pdf = new PdfScan(this, context, totals, null, 0);
            try
            {
                if (!pdf.Read(file))
                {
                    context.OnEvent(FileEvent.NotScanned(null, NotScannedReason.ArchiveTooLarge));
                }

                return totals.PdfResult(length, pdf.Opened);
            }
            catch (Exception ex) when (BelongsToFile(ex))
            {
                return Failed(ex, totals.PdfResult(length, pdf.Opened));
            }
        }
    }

    /// <summary>
    /// Reads the PDF entry <paramref name="name"/> (<see langword="null"/> in a gzip file on disk) whose first
    /// <paramref name="n"/> bytes are in the read buffer and the rest in <paramref name="data"/>, like a PDF on disk.
    /// Returns <see langword="null"/> when it's larger than <see cref="PdfLimit"/> or Windows won't lock memory for it:
    /// it's then listed as a container, what was read so far has been scanned raw, and the caller scans the rest raw.
    /// </summary>
    private EntryOutcome? ReadInnerPdf(Stream data, int n, string? name, int depth, ScanContext context, ArchiveTotals totals)
    {
        using var copy = new EntryCopy();
        CopyOutcome copied;
        bool damaged = false;
        try
        {
            copied = CopyEntry(data, n, PdfLimit, copy, context, totals);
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
            FeedPdf(part, name, context);
            _session.Complete(_findings);
            Emit(context, name);
        }

        switch (copied)
        {
            case CopyOutcome.TooLarge:
                ScanPartRaw(copy.Data);
                return EntryOutcome.TooLarge;
            case CopyOutcome.NotLocked:
                totals.NestedNotLocked++;
                goto case CopyOutcome.OverLimit;
            case CopyOutcome.OverLimit:
                context.OnEvent(FileEvent.NotScanned(name, NotScannedReason.Container));
                FeedPdf(copy.Data, name, context);
                FeedPdf(_buffer.AsSpan(0, copy.Pending), name, context);
                return null;
        }

        if (!new PdfScan(this, context, totals, name, depth).Read(copy.Data))
        {
            return EntryOutcome.TooLarge;
        }

        return damaged ? EntryOutcome.Damaged : EntryOutcome.Read;
    }

    private void FeedPdf(ReadOnlySpan<byte> data, string? entry, ScanContext context)
    {
        for (int i = 0; i < data.Length; i += BufferSize)
        {
            _session.Feed(data.Slice(i, Math.Min(BufferSize, data.Length - i)), _findings);
            Emit(context, entry);
            context.Checkpoint();
        }
    }

    private static byte[] CreateBlank()
    {
        byte[] b = new byte[64 << 10];
        b.AsSpan().Fill((byte)' ');
        return b;
    }

    /// <summary>
    /// Reads one PDF, on disk or in an archive, and holds what's kept while doing so: each PDF gets a new one, so
    /// nothing carries over from one PDF to the next. The buffers, the detection session and the limits are the
    /// scanner's.
    /// </summary>
    /// <param name="scanner">The scanner reading the file.</param>
    /// <param name="context">Where events go, and the checks for Ctrl+C and pause.</param>
    /// <param name="totals">The totals of the file on disk, which the PDF counts toward.</param>
    /// <param name="pdfName">
    /// The PDF's entry in an archive, put in front of the entries of its pages and streams; <see langword="null"/> on
    /// disk, or in a gzip file on disk.
    /// </param>
    /// <param name="archiveDepth">
    /// The depth of that archive, so a ZIP attached to the PDF is opened only where one in the archive would be.
    /// </param>
    private sealed class PdfScan(FileScanner scanner, ScanContext context, ArchiveTotals totals, string? pdfName, int archiveDepth)
    {
        // The content and forms decoded or copied so far, and whether reading one again was refused (see CountRepeat).
        private readonly HashSet<PdfStream> _decoded = new(ReferenceEqualityComparer.Instance);
        private bool _repeatsCut;

        // How long the table of object numbers and positions at the start of each object stream is.
        private readonly Dictionary<PdfStream, int> _positionTables = new(ReferenceEqualityComparer.Instance);

        // The entry of the page or stream being read.
        private string? _entry;

        // Problems, each listed once per PDF or page: see ListProblems and ContentOutcome.
        private string? _damagedFirst;
        private readonly HashSet<string> _damaged = [];
        private string? _unsupportedFirst;
        private readonly HashSet<string> _unsupported = [];
        private string? _containerListed;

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

        /// <summary>False once the PDF turns out not to be one cardsift can open.</summary>
        public bool Opened { get; private set; } = true;

        /// <summary>
        /// Reads the PDF in <paramref name="file"/>, a locked copy. Returns false when its streams expand past the
        /// expansion limit.
        /// </summary>
        public bool Read(ArraySegment<byte> file)
        {
            bool fits = true;
            try
            {
                using var arenas = new PdfArenas(PdfTextExtractor.MaxFormDepth + 1, scanner.PdfContentLimit,
                    scanner.CreateLockedBuffer);
                ReadParts(file, arenas);
            }
            catch (PdfTooLargeException)
            {
                fits = false;
            }
            catch (Exception ex) when (ParserFailed(ex))
            {
                // Stops this PDF only: what was read of it counts, and the rest of the archive it's in is still read.
                context.OnEvent(FileEvent.NotScanned(pdfName, NotScannedReason.Damaged) with { Error = ex });
            }

            ListProblems();
            if (_repeatsCut && fits)
            {
                context.OnEvent(FileEvent.NotScanned(pdfName, NotScannedReason.ArchiveTooLarge)); // this PDF; the archive goes on
            }

            if (Opened)
            {
                totals.PdfsOpened++;
            }

            return fits;
        }

        /// <summary>
        /// The entry of a page or stream of the PDF being read: <c>page 3</c>, or <c>docs/a.pdf &gt; page 3</c> in an archive.
        /// </summary>
        private string Part(string part) => pdfName is null ? part : $"{pdfName} > {part}";

        /// <summary>The three passes; only the raw one for a PDF that can't be opened.</summary>
        private void ReadParts(ArraySegment<byte> file, PdfArenas arenas)
        {
            if (Load(file, arenas[0]) is not { } pdf)
            {
                return; // read raw already
            }

            // Pass 1: the file raw, without what the other passes read.
            ScanRaw(file, [.. pdf.Doc.Streams.Where(pdf.Blanked.Contains).Select(s => (s.Start, s.Length))]);
            if (pdf.NeedsPassword)
            {
                // Read raw only, outside the fallback in Load: a problem while reporting doesn't rescan it.
                context.OnEvent(FileEvent.NotScanned(pdfName, NotScannedReason.Encrypted));
                Opened = false; // listed as encrypted instead
                return;
            }

            HashSet<PdfStream> read = ScanPages(pdf, arenas);
            ScanOtherStreams(pdf, read);
        }

        /// <summary>
        /// Parses the PDF, decrypting it in place first if it opens without a password. One the parser can't make sense of
        /// is read raw and listed here, and the result is <see langword="null"/>.
        /// </summary>
        private LoadedPdf? Load(ArraySegment<byte> file, LockedArena arena)
        {
            try
            {
                PdfDocument doc = PdfDocument.Load(file, context.Cancellation);
                if (doc.Encrypted)
                {
                    using PdfSecurity? security = PdfSecurity.Open(doc, file);
                    if (security is null)
                    {
                        return new LoadedPdf(doc, file, [], [], NeedsPassword: true);
                    }

                    // In place, in the locked copy; the read buffer holds AES output on the way and is cleared after.
                    security.DecryptDocument(doc, file, scanner._buffer, context.Cancellation);
                }

                ReadObjectStreams(doc, file, arena);
                List<PdfPage> pages = doc.Pages();
                return new LoadedPdf(doc, file, pages, StreamsReadDecoded(doc, pages), NeedsPassword: false);
            }
            catch (Exception ex) when (ex is PdfTooLargeException || ParserFailed(ex))
            {
                // Nothing is lost to a file the parser can't make sense of, or to a bomb in its object streams: the whole
                // file is read raw, as cardsift 0.2.0 did.
                ScanRaw(file, []);
                Opened = false;
                if (ex is PdfTooLargeException)
                {
                    throw;
                }

                context.OnEvent(FileEvent.NotScanned(pdfName, NotScannedReason.Damaged) with { Error = ex });
                return null;
            }
        }

        /// <summary>
        /// Pass 2: the text of each page. Returns the streams it read. One that couldn't be decoded into locked memory isn't
        /// among them, so pass 3 reads it through the read buffer.
        /// </summary>
        private HashSet<PdfStream> ScanPages(LoadedPdf pdf, PdfArenas arenas)
        {
            PdfDocument doc = pdf.Doc;
            var read = new HashSet<PdfStream>(ReferenceEqualityComparer.Instance);
            var fonts = new Dictionary<PdfDict, PdfFont>(ReferenceEqualityComparer.Instance);
            var maps = new PdfCMaps(s => DecodeFontMap(doc, pdf.File, s));
            var sink = new PdfTextSink(scanner._buffer, n =>
            {
                scanner._session.Feed(scanner._buffer.AsSpan(0, n), scanner._findings);
                scanner.Emit(context, _entry);
                context.Checkpoint();
            });

            PdfFont Font(PdfDict dict)
            {
                if (!fonts.TryGetValue(dict, out PdfFont? f))
                {
                    f = PdfFont.Load(doc, dict, maps);
                    fonts[dict] = f;
                }

                return f;
            }

            Memory<byte> Form(PdfStream form, int depth) => DecodeForm(pdf, form, arenas[depth], read);

            var extractor = new PdfTextExtractor(doc, Font, sink, Form, context.Checkpoint);
            for (int i = 0; i < pdf.Pages.Count; i++)
            {
                PdfPage page = pdf.Pages[i];
                _entry = Part("page " + (i + 1).ToString(CultureInfo.InvariantCulture));
                scanner._session.Reset();
                scanner._findings.Clear();
                sink.Reset();
                extractor.Reset();

                LockedArena content = arenas[0];
                bool readable = DecodePageContent(pdf, page, content, read);
                if (readable)
                {
                    extractor.Run(content.Data.Span, page.Resources, PdfMatrix.Identity);
                }

                content.Truncate(0);
                bool annotations = ReadAnnotations(doc, page, extractor, sink, Form);
                sink.Flush();
                scanner._session.Complete(scanner._findings);
                scanner.Emit(context, _entry);
                if (readable || annotations)
                {
                    totals.PdfPages++;
                }

                context.Checkpoint();
            }

            _entry = null;
            return read;
        }

        /// <summary>
        /// Decodes the parts of a page's content into <paramref name="content"/>, and adds them to <paramref name="read"/>.
        /// Returns false, adding none, when one of them can't be read, or when all of them were read with other pages.
        /// </summary>
        private bool DecodePageContent(LoadedPdf pdf, PdfPage page, LockedArena content, HashSet<PdfStream> read)
        {
            content.Truncate(0);
            var parts = new List<PdfStream>();
            foreach (PdfStream part in page.Contents)
            {
                PdfDecode outcome = DecodePdfStream(pdf.Doc, pdf.File, part, content);
                if (outcome == PdfDecode.Repeat)
                {
                    continue; // read with another page; this page's other parts may be its own
                }

                // Parts of a page's content are one stream split anywhere (section 7.8.2); a line break between them
                // keeps the last token of one from running into the first of the next.
                if (!ContentOutcome(outcome) || content.Reserve(1) != LockedArena.Growth.Ok)
                {
                    return false;
                }

                content.Free.AsSpan()[0] = (byte)'\n';
                content.Commit(1);
                parts.Add(part);
            }

            if (parts.Count == 0 && page.Contents.Count > 0)
            {
                return false; // all of it was read with other pages
            }

            read.UnionWith(parts);
            return true;
        }

        /// <summary>
        /// Decodes a form, or an annotation's appearance, into <paramref name="arena"/>, and adds it to
        /// <paramref name="read"/>. Returns what can be read of it: nothing if it can't be decoded.
        /// </summary>
        private Memory<byte> DecodeForm(LoadedPdf pdf, PdfStream form, LockedArena arena, HashSet<PdfStream> read)
        {
            arena.Truncate(0);
            PdfDecode outcome = DecodePdfStream(pdf.Doc, pdf.File, form, arena);
            if (outcome == PdfDecode.Repeat)
            {
                return Memory<byte>.Empty;
            }

            if (outcome is PdfDecode.Ok or PdfDecode.Damaged)
            {
                read.Add(form);
            }

            return ContentOutcome(outcome) ? arena.Data : Memory<byte>.Empty;
        }

        /// <summary>
        /// Pass 3: the streams left out of the raw pass that aren't in <paramref name="read"/>, read like ZIP entries.
        /// </summary>
        private void ScanOtherStreams(LoadedPdf pdf, HashSet<PdfStream> read)
        {
            PdfDocument doc = pdf.Doc;
            ArraySegment<byte> file = pdf.File;
            foreach (PdfStream s in doc.Streams)
            {
                PdfFilter filter = doc.FilterOf(s.Dict);
                if (read.Contains(s) || !pdf.Blanked.Contains(s) || filter == PdfFilter.Other || NotText(doc, s.Dict))
                {
                    continue;
                }

                string name = Part("object " + s.ObjectNumber.ToString(CultureInfo.InvariantCulture));
                using var input = new MemoryStream(file.Array!, file.Offset + s.Start, s.Length, writable: false);
                using Stream data = filter == PdfFilter.None ? input : OpenPdfStream(doc, file, s, filter);
                switch (scanner.ReadEntry(data, InflateRead, name, archiveDepth, ContextFor(s), totals))
                {
                    case EntryOutcome.Damaged:
                        _damagedFirst ??= name;
                        _damaged.Add(name);
                        break;
                    case EntryOutcome.TooLarge:
                        throw new PdfTooLargeException();
                    default:
                        break;
                }
            }
        }

        /// <summary>
        /// The context for reading <paramref name="s"/> in the third pass. In an object stream, a number in the table of
        /// object numbers and positions (<c>3055 104200 3056 104377</c>) is rated as one in a list of numbers.
        /// </summary>
        private ScanContext ContextFor(PdfStream s)
        {
            ScanContext inPdf = context with { InPdf = true };
            if (!_positionTables.TryGetValue(s, out int table) || table == 0)
            {
                return inPdf;
            }

            Action<FileEvent> onEvent = context.OnEvent;
            return inPdf with
            {
                OnEvent = e => onEvent(e.Finding is { } f && f.ByteOffset < table
                    ? e with { Finding = f.WithEvidence(Evidence.NumberList) }
                    : e),
            };
        }

        /// <summary>
        /// Object streams hold most objects in newer files, including the page tree. Their objects are parsed and the
        /// decoded data cleared again; the third pass reads them for card data. One that can't be decoded is listed.
        /// </summary>
        private void ReadObjectStreams(PdfDocument doc, ArraySegment<byte> file, LockedArena arena)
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
                    _positionTables[s] = doc.AddObjectStream(arena.Data.Span, s); // a damaged one is listed by the third pass
                }
                else if (outcome == PdfDecode.Unsupported)
                {
                    // Read in no pass: listed under its own entry.
                    _entry = Part("object " + s.ObjectNumber.ToString(CultureInfo.InvariantCulture));
                    ContentOutcome(outcome);
                    _entry = null;
                }
                else
                {
                    // Too large, or no locked memory for it: pass 3 still reads it through the read buffer, but the pages
                    // and objects in it are missed, so the PDF is listed as not fully opened, once.
                    if (outcome == PdfDecode.NotLocked)
                    {
                        totals.NestedNotLocked++;
                    }

                    if (!listed)
                    {
                        listed = true;
                        context.OnEvent(FileEvent.NotScanned(pdfName, NotScannedReason.Container));
                    }
                }

                context.Cancellation.ThrowIfCancellationRequested();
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
        private void ScanRaw(ArraySegment<byte> file, List<(int Start, int Length)> blanks)
        {
            scanner._session.Reset();
            scanner._findings.Clear();
            int pos = 0;
            foreach ((int start, int length) in blanks)
            {
                int end = start + length;
                if (end <= pos)
                {
                    continue;
                }

                scanner.FeedPdf(file.AsSpan(pos, Math.Max(start - pos, 0)), pdfName, context);
                for (int left = end - Math.Max(start, pos); left > 0; left -= Blank.Length)
                {
                    scanner.FeedPdf(Blank.AsSpan(0, Math.Min(left, Blank.Length)), pdfName, context);
                }

                pos = end;
            }

            scanner.FeedPdf(file.AsSpan(pos), pdfName, context);
            scanner._session.Complete(scanner._findings);
            scanner.Emit(context, pdfName);
        }

        /// <summary>
        /// Notes a content stream that couldn't be read for the current page and returns whether what was decoded can be
        /// read (all of it, or the start of a damaged stream).
        /// </summary>
        private bool ContentOutcome(PdfDecode outcome)
        {
            switch (outcome)
            {
                case PdfDecode.Ok:
                    return true;
                case PdfDecode.Damaged:
                    _damagedFirst ??= _entry;
                    _damaged.Add(_entry ?? "");
                    return true;
                case PdfDecode.Unsupported:
                    _unsupportedFirst ??= _entry;
                    _unsupported.Add(_entry ?? "");
                    return false;
                case PdfDecode.NotLocked:
                    totals.NestedNotLocked++;
                    goto default;
                default:
                    // Too large, or no locked memory for it: listed like an archive that isn't opened, once per page.
                    if (_containerListed != _entry)
                    {
                        _containerListed = _entry;
                        context.OnEvent(FileEvent.NotScanned(_entry, NotScannedReason.Container));
                    }

                    return false;
            }
        }

        /// <summary>
        /// Pages and streams with damaged content, and pages compressed in a way cardsift can't decode, each listed once per
        /// PDF with the number of pages or streams, like ZIP entries in an unsupported method.
        /// </summary>
        private void ListProblems()
        {
            if (_unsupported.Count > 0)
            {
                context.OnEvent(FileEvent.NotScanned(_unsupportedFirst, NotScannedReason.UnsupportedCompression, _unsupported.Count));
            }

            if (_damaged.Count > 0)
            {
                context.OnEvent(FileEvent.NotScanned(_damagedFirst, NotScannedReason.Damaged, _damaged.Count));
            }
        }

        /// <summary>
        /// Decodes a stream and adds it to <paramref name="arena"/>. The first time, what it decompresses to counts toward
        /// the expansion limit; an uncompressed one doesn't, because it was counted as part of the PDF and streams don't
        /// overlap. After that it counts toward the limit on repeats, and past it nothing is added.
        /// </summary>
        private PdfDecode DecodePdfStream(PdfDocument doc, ArraySegment<byte> file, PdfStream s, LockedArena arena)
        {
            bool repeat = !_decoded.Add(s);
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
                    PdfDecode outcome = Decode(OpenPdfStream(doc, file, s, filter), arena, repeat);
                    if (outcome == PdfDecode.Damaged && arena.Length == start && filter is PdfFilter.Flate or PdfFilter.Ascii85Flate)
                    {
                        // Some programs leave out the zlib header, and the data can look like it has one.
                        outcome = Decode(OpenPdfStream(doc, file, s, filter, raw: true), arena, repeat);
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
                    int room = Math.Min(InflateRead, scanner.PdfContentLimit - arena.Length);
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

                    if (repeat ? !CountRepeat(n) : !totals.Expanded.TryTake(n))
                    {
                        free.AsSpan(0, n).Clear();
                        return repeat ? PdfDecode.Repeat : throw new PdfTooLargeException();
                    }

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
            if (totals.RepeatsSpent || !totals.PdfRepeated.TryTake(n))
            {
                totals.RepeatsSpent = true;
                _repeatsCut = true;
                return false;
            }

            return true;
        }

        /// <summary>Counts decoded font maps toward the expansion limit, but not as bytes scanned; past it, reading the PDF stops.</summary>
        private void CountExpanded(long n)
        {
            if (!totals.Expanded.TryTake(n))
            {
                throw new PdfTooLargeException();
            }

            totals.PdfCopied += n;
        }

        /// <summary>
        /// A stream that decodes <paramref name="s"/>. Whether Flate data has a zlib header is decided from its first bytes,
        /// because some programs leave it out; with <paramref name="raw"/> it's taken to have none. The decoders share one
        /// piece of work memory, so only one stream may be open at a time.
        /// </summary>
        private Stream OpenPdfStream(PdfDocument doc, ArraySegment<byte> file, PdfStream s, PdfFilter filter, bool raw = false)
        {
            ArraySegment<byte> encoded = file.Slice(s.Start, s.Length);
            bool ascii85 = filter is PdfFilter.Ascii85 or PdfFilter.Ascii85Flate or PdfFilter.Ascii85Lzw;
            Stream Input() => ascii85
                ? new PdfAscii85Stream(encoded, scanner._pdfWork.Slice(PdfLzwStream.WorkSize, PdfAscii85Stream.WorkSize))
                : new MemoryStream(encoded.Array!, encoded.Offset, encoded.Count, writable: false);

            switch (filter)
            {
                case PdfFilter.Flate or PdfFilter.Ascii85Flate:
                    bool zlib = false;
                    if (!raw)
                    {
                        using Stream start = Input();
                        Span<byte> header = stackalloc byte[2];
                        zlib = StartsWithZlibHeader(start, header);
                    }

                    return zlib
                        ? new ZLibStream(Input(), CompressionMode.Decompress)
                        : new DeflateStream(Input(), CompressionMode.Decompress);
                case PdfFilter.Lzw or PdfFilter.Ascii85Lzw:
                    return new PdfLzwStream(Input(), doc.EarlyChange(s.Dict), scanner._pdfWork[..PdfLzwStream.WorkSize]);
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

        /// <summary>
        /// Whether <paramref name="data"/> starts with a zlib header (RFC 1950) that .NET can read: Deflate, a valid check
        /// value, and no preset dictionary (FDICT, 0x20).
        /// </summary>
        /// <remarks>
        /// PDF has no way to give a dictionary, so data that asks for one is damaged. <see cref="ZLibStream"/> throws an
        /// internal kind of <see cref="IOException"/> for it, which would pass for a disk error and stop the whole file.
        /// Read without a header instead, it gives the usual <see cref="InvalidDataException"/>.
        /// </remarks>
        private static bool HasZlibHeader(ReadOnlySpan<byte> data) =>
            data.Length >= 2 && (data[0] & 0x0F) == 8 && data[0] >> 4 <= 7 && ((data[0] << 8) | data[1]) % 31 == 0
            && (data[1] & 0x20) == 0;

        /// <summary>A PDF that was parsed, and decrypted if needed.</summary>
        /// <param name="Doc">Its objects.</param>
        /// <param name="File">The locked copy they point into.</param>
        /// <param name="Pages">Its pages; none when it needs a password.</param>
        /// <param name="Blanked">The streams read in the second and third passes, so blanked out of the raw one.</param>
        /// <param name="NeedsPassword">Whether it can only be read raw.</param>
        private sealed record LoadedPdf(PdfDocument Doc, ArraySegment<byte> File, List<PdfPage> Pages,
            HashSet<PdfStream> Blanked, bool NeedsPassword);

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
}
