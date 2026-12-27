using System.Globalization;
using Cardsift.Pdf.Fuzz;
using SharpFuzz;

// --write-corpus DIR: writes the seed PDFs that libFuzzer starts from.
if (args.Length == 2 && args[0] == "--write-corpus")
{
    Directory.CreateDirectory(args[1]);
    foreach ((string name, byte[] data) in Seeds.All)
    {
        File.WriteAllBytes(Path.Combine(args[1], name + ".pdf"), data);
    }

    return;
}

// --self-test N: runs the fuzz properties on the seeds and N damaged copies of them, without libFuzzer.
if (args.Length == 2 && args[0] == "--self-test")
{
    int count = int.Parse(args[1], CultureInfo.InvariantCulture);
    foreach ((string name, byte[] data) in Seeds.All)
    {
        // A seed the parser can't read would leave its part of the parser untested without anyone noticing.
        if (!FuzzTarget.Check(data).Contains("4111", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"The text of the seed {name} wasn't read.");
        }
    }

    // Each input depends only on its number, so a failure can be repeated whatever the number of threads.
    Parallel.For(0, count, n =>
    {
        byte[] input = Damage(new Random(n));
        try
        {
            FuzzTarget.Check(input);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Self-test input {n} failed: {Convert.ToBase64String(input)}", ex);
        }
    });

    Console.WriteLine($"Self-test passed: {Seeds.All.Count} seeds and {count} damaged copies.");
    return;
}

Fuzzer.LibFuzzer.Run(data => FuzzTarget.Check(data));

// A seed with a few bytes changed, or pieces removed, repeated or taken from another seed.
static byte[] Damage(Random random)
{
    var data = new List<byte>(Seeds.All[random.Next(Seeds.All.Count)].Data);
    for (int left = random.Next(1, 8); left > 0 && data.Count > 0; left--)
    {
        int at = random.Next(data.Count);
        int length = random.Next(1, Math.Min(64, data.Count - at) + 1);
        switch (random.Next(5))
        {
            case 0:
                data[at] = (byte)random.Next(256);
                break;
            case 1:
                data[at] = (byte)"0123456789<>[]()/ \n"[random.Next(19)];
                break;
            case 2:
                data.RemoveRange(at, length);
                break;
            case 3:
                data.InsertRange(random.Next(data.Count + 1), data.GetRange(at, length));
                break;
            default:
                byte[] other = Seeds.All[random.Next(Seeds.All.Count)].Data;
                int from = random.Next(other.Length);
                data.InsertRange(at, other[from..Math.Min(from + length, other.Length)]);
                break;
        }
    }

    return [.. data];
}
