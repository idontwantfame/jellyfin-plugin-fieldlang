using System.Reflection;

/// <summary>Marks a regression test for one audit finding.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class RegressionAttribute(string finding, string behaviour) : Attribute
{
    public string Finding { get; } = finding;

    public string Behaviour { get; } = behaviour;
}

/// <summary>Runs every regression test on its own server and reports all failures, not only the first.</summary>
public static class RegressionRunner
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);

    public static async Task<int> RunAllAsync()
    {
        var tests = Assembly.GetExecutingAssembly().GetTypes()
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Static))
            .Select(method => (Method: method, Info: method.GetCustomAttribute<RegressionAttribute>()))
            .Where(test => test.Info is not null)
            .OrderBy(test => test.Info!.Finding, StringComparer.Ordinal)
            .ThenBy(test => test.Method.Name, StringComparer.Ordinal)
            .ToList();
        var failures = new List<string>();
        foreach (var (method, info) in tests)
        {
            try
            {
                // The plugin instance is static, so the tests cannot run in parallel.
                using var server = new FakeServer();
                await ((Task)method.Invoke(null, new object[] { server })!).WaitAsync(TestTimeout);
            }
            catch (Exception ex)
            {
                var cause = (ex as TargetInvocationException)?.InnerException ?? ex;
                failures.Add($"{info!.Finding} {info.Behaviour}: {cause.GetType().Name}: {cause.Message}");
            }
        }

        foreach (var failure in failures)
        {
            Console.WriteLine("FAILED " + failure);
        }

        return failures.Count == 0
            ? tests.Count
            : throw new InvalidOperationException($"{failures.Count} of {tests.Count} regression tests failed");
    }
}

/// <summary>Assertions that say what was expected.</summary>
public static class Expect
{
    public static void True(bool value, string message)
    {
        if (!value)
        {
            throw new InvalidOperationException(message);
        }
    }

    public static void Equal<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new InvalidOperationException($"{what}: expected '{expected}', got '{actual}'");
        }
    }

    public static async Task Throws(Func<Task> action, string message)
    {
        try
        {
            await action();
        }
        catch (Exception)
        {
            return;
        }

        throw new InvalidOperationException(message);
    }
}
