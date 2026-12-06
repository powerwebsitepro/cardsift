using System.Text;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using Cardsift.Detection;

namespace Cardsift.Benchmarks;

/// <summary>Detector throughput on 64 MB of typical inputs, fed in 1 MB chunks like the scanner does.</summary>
[MemoryDiagnoser]
public class DetectionBenchmarks
{
    private const int Size = 64 << 20;
    private const int Chunk = 1 << 20;

    private readonly List<Finding> _findings = [];
    private DetectionSession _session = null!;
    private byte[] _data = [];

    [Params("log-text", "utf16-text", "random-binary", "digits-heavy")]
    public string Input { get; set; } = "";

    [GlobalSetup]
    public void Setup()
    {
        _session = new DetectionSession();
        var random = new Random(42);
        _data = Input switch
        {
            "log-text" => Repeat(Encoding.ASCII.GetBytes(
                "2026-12-06 12:00:00 INFO request id=8f3a2c user=alice amount=19.99 status=ok items=3 ref=ABCD1234\n")),
            "utf16-text" => Repeat(Encoding.Unicode.GetBytes(
                "2026-12-06 12:00:00 INFO request id=8f3a2c user=alice amount=19.99 status=ok items=3\r\n")),
            "digits-heavy" => Repeat(Encoding.ASCII.GetBytes(
                "4111 2222 3333 4444; 5555-6666-7777-8888 1234567890123 B1234567890123456^X^ ;98765432109876=\n")),
            _ => RandomBytes(random),
        };
    }

    private static byte[] Repeat(byte[] line)
    {
        var data = new byte[Size];
        for (int i = 0; i < Size; i += line.Length)
        {
            line.AsSpan(0, Math.Min(line.Length, Size - i)).CopyTo(data.AsSpan(i));
        }

        return data;
    }

    private static byte[] RandomBytes(Random random)
    {
        var data = new byte[Size];
        random.NextBytes(data);
        return data;
    }

    [Benchmark]
    public int Scan()
    {
        _session.Reset();
        _findings.Clear();
        for (int offset = 0; offset < _data.Length; offset += Chunk)
        {
            _session.Feed(_data.AsSpan(offset, Math.Min(Chunk, _data.Length - offset)), _findings);
        }

        _session.Complete(_findings);
        return _findings.Count;
    }

    [GlobalCleanup]
    public void Cleanup() => _session.Dispose();
}

public static class Program
{
    public static void Main(string[] args) => BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
}
