using System;
using System.Collections;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace VpnScanner.Tests.E2E.TestFramework;

public class AssertionException : Exception
{
    public AssertionException(string message) : base(message) { }
}

public static class Assert
{
    public static void True(bool condition, string message = "")
    {
        if (!condition)
            throw new AssertionException(string.IsNullOrWhiteSpace(message) ? "Expected True, but was False." : message);
    }

    public static void False(bool condition, string message = "")
    {
        if (condition)
            throw new AssertionException(string.IsNullOrWhiteSpace(message) ? "Expected False, but was True." : message);
    }

    public static void Equal<T>(T expected, T actual, string message = "")
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            var msg = string.IsNullOrWhiteSpace(message)
                ? $"Expected: [{expected}], Actual: [{actual}]"
                : $"{message} (Expected: [{expected}], Actual: [{actual}])";
            throw new AssertionException(msg);
        }
    }

    public static void NotEqual<T>(T notExpected, T actual, string message = "")
    {
        if (EqualityComparer<T>.Default.Equals(notExpected, actual))
        {
            var msg = string.IsNullOrWhiteSpace(message)
                ? $"Value should not equal: [{notExpected}]"
                : $"{message} (Value should not equal: [{notExpected}])";
            throw new AssertionException(msg);
        }
    }

    public static void NotNull(object? obj, string message = "")
    {
        if (obj is null)
            throw new AssertionException(string.IsNullOrWhiteSpace(message) ? "Expected non-null object, but was null." : message);
    }

    public static void Null(object? obj, string message = "")
    {
        if (obj is not null)
            throw new AssertionException(string.IsNullOrWhiteSpace(message) ? $"Expected null, but was [{obj}]." : message);
    }

    public static void Contains(string substring, string fullString, string message = "")
    {
        NotNull(fullString, "fullString cannot be null");
        if (!fullString.Contains(substring, StringComparison.OrdinalIgnoreCase))
        {
            var msg = string.IsNullOrWhiteSpace(message)
                ? $"Expected string to contain: [{substring}]"
                : $"{message} (Missing: [{substring}])";
            throw new AssertionException(msg);
        }
    }

    public static void DoesNotContain(string substring, string fullString, string message = "")
    {
        if (fullString != null && fullString.Contains(substring, StringComparison.OrdinalIgnoreCase))
        {
            var msg = string.IsNullOrWhiteSpace(message)
                ? $"Expected string NOT to contain: [{substring}]"
                : $"{message} (Contained: [{substring}])";
            throw new AssertionException(msg);
        }
    }

    public static void Matches(string pattern, string input, string message = "")
    {
        NotNull(input, "input cannot be null");
        if (!Regex.IsMatch(input, pattern))
        {
            var msg = string.IsNullOrWhiteSpace(message)
                ? $"Input [{input}] does not match pattern [{pattern}]"
                : $"{message} (Pattern: [{pattern}], Input: [{input}])";
            throw new AssertionException(msg);
        }
    }

    public static void InRange(long value, long min, long max, string message = "")
    {
        if (value < min || value > max)
        {
            var msg = string.IsNullOrWhiteSpace(message)
                ? $"Value [{value}] is outside expected range [{min} - {max}]"
                : $"{message} (Value [{value}] outside [{min} - {max}])";
            throw new AssertionException(msg);
        }
    }

    public static void NotEmpty(IEnumerable collection, string message = "")
    {
        NotNull(collection, "Collection is null");
        var enumerator = collection.GetEnumerator();
        try
        {
            if (!enumerator.MoveNext())
                throw new AssertionException(string.IsNullOrWhiteSpace(message) ? "Expected collection to be non-empty." : message);
        }
        finally
        {
            (enumerator as IDisposable)?.Dispose();
        }
    }

    public static TException Throws<TException>(Action action, string message = "") where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException ex)
        {
            return ex;
        }
        catch (Exception ex)
        {
            throw new AssertionException($"Expected exception of type {typeof(TException).Name}, but caught {ex.GetType().Name}: {ex.Message}");
        }

        throw new AssertionException(string.IsNullOrWhiteSpace(message)
            ? $"Expected exception of type {typeof(TException).Name}, but no exception was thrown."
            : message);
    }

    public static async Task<TException> ThrowsAsync<TException>(Func<Task> asyncAction, string message = "") where TException : Exception
    {
        try
        {
            await asyncAction();
        }
        catch (TException ex)
        {
            return ex;
        }
        catch (Exception ex)
        {
            throw new AssertionException($"Expected exception of type {typeof(TException).Name}, but caught {ex.GetType().Name}: {ex.Message}");
        }

        throw new AssertionException(string.IsNullOrWhiteSpace(message)
            ? $"Expected exception of type {typeof(TException).Name}, but no exception was thrown."
            : message);
    }
}
