namespace Thesis.Tests;

internal static partial class TestSupport
{
    internal static void AssertEqual<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new UnreachableException($"Expected '{expected}', got '{actual}'.");
        }
    }

    internal static void AssertContains(string text, string expected)
    {
        if (!text.Contains(expected, StringComparison.Ordinal))
        {
            throw new UnreachableException($"Expected text to contain '{expected}'.");
        }
    }

    internal static void AssertDoesNotContain(string text, string unexpected)
    {
        if (text.Contains(unexpected, StringComparison.Ordinal))
        {
            throw new UnreachableException($"Expected text not to contain '{unexpected}'.");
        }
    }

    internal static void AssertBytesEqual(byte[] expected, byte[] actual)
    {
        if (!expected.SequenceEqual(actual))
        {
            throw new UnreachableException($"Expected bytes '{Convert.ToHexString(expected)}', got '{Convert.ToHexString(actual)}'.");
        }
    }
}
