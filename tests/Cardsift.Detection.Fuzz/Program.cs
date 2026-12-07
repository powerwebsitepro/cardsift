using System.Globalization;
using System.Text;
using Cardsift.Detection.Fuzz;
using SharpFuzz;

// --self-test N: runs the fuzz properties on N generated inputs without libFuzzer (quick local check).
if (args.Length == 2 && args[0] == "--self-test")
{
    int count = int.Parse(args[1], CultureInfo.InvariantCulture);
    var random = new Random(12345);
    string[] tokens =
    [
        "4111111111111111", "378282246310005", "30569309025904", "4111 1111 1111 1111", "3782-822463-10005",
        ";4111111111111111=2512101?", "%B4111111111111111^DOE/J^2512101000?", "B5555555555554444^AB^2601201",
        " ", "-", "\n", "\r\n", "=", "^", "%", ";", "?", "B", "x", "_", "é", "\0",
    ];
    for (int n = 0; n < count; n++)
    {
        var sb = new StringBuilder();
        int parts = random.Next(0, 30);
        for (int k = 0; k < parts; k++)
        {
            sb.Append(random.Next(3) == 0 ? random.Next(10).ToString(CultureInfo.InvariantCulture) : tokens[random.Next(tokens.Length)]);
        }

        byte[] bytes = (random.Next(4)) switch
        {
            0 => Encoding.Unicode.GetBytes(sb.ToString()),
            1 => Encoding.BigEndianUnicode.GetBytes(sb.ToString()),
            2 => RandomBytes(random),
            _ => Encoding.UTF8.GetBytes(sb.ToString()),
        };
        FuzzTarget.Check(bytes);
    }

    Console.WriteLine($"Self-test passed: {count} inputs.");
    return;
}

Fuzzer.LibFuzzer.Run(FuzzTarget.Check);

static byte[] RandomBytes(Random random)
{
    var b = new byte[random.Next(0, 300)];
    random.NextBytes(b);
    return b;
}
