using System.Diagnostics.CodeAnalysis;

namespace Everywhere.Modding.Abstractions;

/// <summary>
/// Exception thrown when an assertion in <see cref="ModDevAssert"/> fails.
/// </summary>
public sealed class ModDevAssertionException(string message) : Exception(message);

/// <summary>
/// Provides lightweight, zero-dependency assertions for <see cref="ModDevTestAttribute"/> tests running
/// inside the isolated Everywhere Mod Dev Host.
/// </summary>
public static class ModDevAssert
{
    /// <summary>
    /// Asserts that <paramref name="condition"/> is <c>true</c>.
    /// </summary>
    public static void True([DoesNotReturnIf(false)] bool condition, string? message = null)
    {
        if (!condition)
        {
            Fail(message ?? "Expected condition to be true, but was false.");
        }
    }

    /// <summary>
    /// Asserts that <paramref name="condition"/> is <c>false</c>.
    /// </summary>
    public static void False([DoesNotReturnIf(true)] bool condition, string? message = null)
    {
        if (condition)
        {
            Fail(message ?? "Expected condition to be false, but was true.");
        }
    }

    /// <summary>
    /// Asserts that <paramref name="expected"/> equals <paramref name="actual"/> using the default equality comparer.
    /// </summary>
    public static void Equal<T>(T expected, T actual, string? message = null)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            Fail(message ?? $"Expected <{FormatValue(expected)}>, but was <{FormatValue(actual)}>.");
        }
    }

    /// <summary>
    /// Asserts that <paramref name="notExpected"/> does not equal <paramref name="actual"/>.
    /// </summary>
    public static void NotEqual<T>(T notExpected, T actual, string? message = null)
    {
        if (EqualityComparer<T>.Default.Equals(notExpected, actual))
        {
            Fail(message ?? $"Expected value not to equal <{FormatValue(notExpected)}>.");
        }
    }

    /// <summary>
    /// Asserts that <paramref name="value"/> is <c>null</c>.
    /// </summary>
    public static void Null(object? value, string? message = null)
    {
        if (value is not null)
        {
            Fail(message ?? $"Expected null, but was <{FormatValue(value)}>.");
        }
    }

    /// <summary>
    /// Asserts that <paramref name="value"/> is not <c>null</c>.
    /// </summary>
    public static void NotNull([NotNull] object? value, string? message = null)
    {
        if (value is null)
        {
            Fail(message ?? "Expected a non-null value, but was null.");
        }
    }

    /// <summary>
    /// Asserts that <paramref name="actual"/> contains <paramref name="expectedSubstring"/> using ordinal comparison.
    /// </summary>
    public static void Contains(string expectedSubstring, string? actual, string? message = null)
    {
        if (actual is null || !actual.Contains(expectedSubstring, StringComparison.Ordinal))
        {
            Fail(message ?? $"Expected string <{FormatValue(actual)}> to contain <{FormatValue(expectedSubstring)}>.");
        }
    }

    /// <summary>
    /// Asserts that invoking <paramref name="action"/> throws <typeparamref name="TException"/> or a derived type.
    /// </summary>
    public static TException Throws<TException>(Action action, string? message = null) where TException : Exception
    {
        ArgumentNullException.ThrowIfNull(action);

        try
        {
            action();
        }
        catch (TException expected)
        {
            return expected;
        }
        catch (Exception unexpected)
        {
            Fail(message ?? $"Expected exception of type {typeof(TException).FullName}, but {unexpected.GetType().FullName} was thrown: {unexpected.Message}");
        }

        throw new ModDevAssertionException(
            message ?? $"Expected exception of type {typeof(TException).FullName}, but no exception was thrown.");
    }

    /// <summary>
    /// Asserts that awaiting <paramref name="action"/> throws <typeparamref name="TException"/> or a derived type.
    /// </summary>
    public static async Task<TException> ThrowsAsync<TException>(Func<Task> action, string? message = null) where TException : Exception
    {
        ArgumentNullException.ThrowIfNull(action);

        try
        {
            await action().ConfigureAwait(false);
        }
        catch (TException expected)
        {
            return expected;
        }
        catch (Exception unexpected)
        {
            Fail(message ?? $"Expected exception of type {typeof(TException).FullName}, but {unexpected.GetType().FullName} was thrown: {unexpected.Message}");
        }

        throw new ModDevAssertionException(
            message ?? $"Expected exception of type {typeof(TException).FullName}, but no exception was thrown.");
    }

    /// <summary>
    /// Unconditionally fails the current test with <paramref name="message"/>.
    /// </summary>
    [DoesNotReturn]
    public static void Fail(string message) => throw new ModDevAssertionException(message);

    private static string FormatValue<T>(T value) => value?.ToString() ?? "null";
}
