using System.IO.Compression;
using System.Text;

namespace Cardsift.Pdf.Fuzz;

/// <summary>
/// Properties that must hold for any input. A violation throws, which the fuzzer reports as a crash.
/// </summary>
/// <remarks>
/// Reads a PDF in the same steps as the scanner (<c>FileScanner.Pdf.cs</c>), but in ordinary memory and with smaller
/// limits: the scanner itself needs Windows to lock its memory. No exception is expected here. The scanner contains
/// one from the parser and logs it, because it can be a bug.
/// </remarks>
internal static class FuzzTarget
{
    // What one input may decode to, streams used again included, and how many glyphs it may show. The scanner has such
    // limits too; these are low enough that an input that takes seconds is a stall and not just a lot of work.
    private const int MaxDecoded = 4 << 20;
    private const int MaxGlyphs = 100_000;

    /// <summary>Checks the properties and returns the text of the PDF's pages.</summary>
    public static string Check(ReadOnlySpan<byte> data)
    {
        // Reading a PDF changes it (decryption is in place), so each time gets its own copy.
        byte[] whole = new Reading(data.ToArray(), textBuffer: 64 << 10, readSize: 4096).Run();
        byte[] pieces = new Reading(data.ToArray(), textBuffer: 16, readSize: 7).Run();

        // 1. The text doesn't depend on how often the sink hands it on, or on how much is decoded at a time.
        if (!whole.AsSpan().SequenceEqual(pieces))
        {
            throw new InvalidOperationException($"The text depends on the buffer sizes: {whole.Length} and {pieces.Length} bytes.");
        }

        // 2. The text is valid UTF-8, with line breaks as its only control characters.
        string text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(whole);
        foreach (Rune r in text.EnumerateRunes())
        {
            if (Rune.IsControl(r) && r.Value != '\n')
            {
                throw new InvalidOperationException($"The text has the control character U+{r.Value:X4}.");
            }
        }

        return text;
    }

    /// <summary>Reads one copy of the input once.</summary>
    private sealed class Reading(byte[] file, int textBuffer, int readSize)
    {
        private readonly byte[] _work = new byte[PdfLzwStream.WorkSize + PdfAscii85Stream.WorkSize];
        private readonly List<byte> _text = [];
        private int _decoded;
        private int _glyphs;

        /// <summary>The text of every page.</summary>
        public byte[] Run()
        {
            PdfDocument doc = PdfDocument.Load(file, CancellationToken.None);
            CheckStreams(doc);
            if (doc.Encrypted)
            {
                using PdfSecurity? security = PdfSecurity.Open(doc, file);
                if (security is null)
                {
                    return []; // needs a password
                }

                security.DecryptDocument(doc, file, new byte[4096], CancellationToken.None);
                CheckStreams(doc);
            }

            foreach (PdfStream s in doc.Streams.Where(s => doc.NameOf(s.Dict["Type"]) == "ObjStm"))
            {
                doc.AddObjectStream(Decode(doc, s), s);
            }

            ReadPages(doc);

            // The scanner's third pass decodes the streams no page used.
            foreach (PdfStream s in doc.Streams)
            {
                Decode(doc, s);
            }

            return [.. _text];
        }

        /// <summary>
        /// 3. Streams lie inside the file, in order and without overlap. The scanner slices the file by them, and its
        /// limit on how far a PDF may expand relies on them not overlapping.
        /// </summary>
        private void CheckStreams(PdfDocument doc)
        {
            int end = 0;
            foreach (PdfStream s in doc.Streams)
            {
                if (s.Start < end || s.Length < 0 || s.Length > file.Length - s.Start)
                {
                    throw new InvalidOperationException($"A stream is out of place: {s.Start}, {s.Length} bytes, after {end}.");
                }

                end = s.Start + s.Length;
            }
        }

        private void ReadPages(PdfDocument doc)
        {
            var fonts = new Dictionary<PdfDict, PdfFont>(ReferenceEqualityComparer.Instance);
            var maps = new PdfCMaps(s => Decode(doc, s));
            byte[] buffer = new byte[textBuffer];
            var sink = new PdfTextSink(buffer, n => _text.AddRange(buffer.AsSpan(0, n)));

            PdfFont Font(PdfDict dict)
            {
                if (!fonts.TryGetValue(dict, out PdfFont? f))
                {
                    f = PdfFont.Load(doc, dict, maps);
                    fonts[dict] = f;
                }

                return f;
            }

            var extractor = new PdfTextExtractor(doc, Font, sink, (form, _) => Decode(doc, form), CountGlyph);
            try
            {
                foreach (PdfPage page in doc.Pages())
                {
                    extractor.Reset();
                    byte[] content = [.. page.Contents.SelectMany(s => Decode(doc, s).Append((byte)'\n'))];
                    extractor.Run(content, page.Resources, PdfMatrix.Identity);
                    sink.NewLine();
                }
            }
            catch (EnoughException)
            {
                // Both readings stop at the same glyph, so their text can still be compared.
            }

            sink.Flush();
        }

        private void CountGlyph()
        {
            if (++_glyphs > MaxGlyphs)
            {
                throw new EnoughException();
            }
        }

        /// <summary>What <paramref name="s"/> decodes to, up to where it's damaged or past the limit.</summary>
        private byte[] Decode(PdfDocument doc, PdfStream s)
        {
            PdfFilter filter = doc.FilterOf(s.Dict);
            byte[] data = Decode(doc, s, filter, zlib: true);
            return data.Length == 0 && filter is PdfFilter.Flate or PdfFilter.Ascii85Flate
                ? Decode(doc, s, filter, zlib: false) // some programs leave out the zlib header
                : data;
        }

        private byte[] Decode(PdfDocument doc, PdfStream s, PdfFilter filter, bool zlib)
        {
            if (filter == PdfFilter.Other)
            {
                return [];
            }

            using var decoded = new MemoryStream();
            using (Stream source = Open(doc, s, filter, zlib))
            {
                // .NET throws away what a read produced before it ran into damage, so what's left of damaged Flate data
                // depends on the size of the reads. cardsift's own decoders give all of it.
                byte[] buffer = new byte[filter is PdfFilter.Flate or PdfFilter.Ascii85Flate ? 4096 : readSize];
                try
                {
                    int n;
                    while ((n = source.Read(buffer, 0, Math.Min(buffer.Length, MaxDecoded - _decoded))) > 0)
                    {
                        decoded.Write(buffer, 0, n);
                        _decoded += n;
                    }
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException)
                {
                    // Damaged: what came before is still read. .NET gives an IOException for Flate data that asks for
                    // a preset dictionary, which a PDF can't have.
                }
            }

            // 4. The decoders leave nothing of what they decoded in their work memory.
            if (_work.AsSpan().ContainsAnyExcept((byte)0))
            {
                throw new InvalidOperationException("A decoder's work memory wasn't cleared.");
            }

            return decoded.ToArray();
        }

        private Stream Open(PdfDocument doc, PdfStream s, PdfFilter filter, bool zlib)
        {
            var encoded = new ArraySegment<byte>(file, s.Start, s.Length);
            Stream input = filter is PdfFilter.Ascii85 or PdfFilter.Ascii85Flate or PdfFilter.Ascii85Lzw
                ? new PdfAscii85Stream(encoded, new ArraySegment<byte>(_work, PdfLzwStream.WorkSize, PdfAscii85Stream.WorkSize))
                : new MemoryStream(file, s.Start, s.Length, writable: false);
            return filter switch
            {
                PdfFilter.Flate or PdfFilter.Ascii85Flate when zlib => new ZLibStream(input, CompressionMode.Decompress),
                PdfFilter.Flate or PdfFilter.Ascii85Flate => new DeflateStream(input, CompressionMode.Decompress),
                PdfFilter.Lzw or PdfFilter.Ascii85Lzw =>
                    new PdfLzwStream(input, doc.EarlyChange(s.Dict), new ArraySegment<byte>(_work, 0, PdfLzwStream.WorkSize)),
                _ => input,
            };
        }
    }

    /// <summary>The input shows more glyphs than are worth reading.</summary>
    private sealed class EnoughException : Exception;
}
