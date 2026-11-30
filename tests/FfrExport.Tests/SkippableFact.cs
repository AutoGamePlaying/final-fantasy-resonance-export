using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace FfrExport.Tests;

/// <summary>
/// Exception thrown by <see cref="TestSkip.Skip"/> to mark a <see cref="SkippableFactAttribute"/>
/// test case as dynamically skipped at runtime in xUnit v2.
/// </summary>
public sealed class TestSkipException : Exception
{
    public TestSkipException(string reason)
        : base(reason)
    {
    }
}

internal static class TestSkip
{
    [DoesNotReturn]
    internal static void Skip(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        throw new TestSkipException(reason);
    }
}

/// <summary>
/// xUnit v2 Fact attribute that converts <see cref="TestSkipException"/> thrown at runtime
/// into a skipped test result rather than a pass or failure.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
[XunitTestCaseDiscoverer("FfrExport.Tests.SkippableFactDiscoverer", "FfrExport.Tests")]
public sealed class SkippableFactAttribute : FactAttribute
{
}

public sealed class SkippableFactDiscoverer : IXunitTestCaseDiscoverer
{
    private readonly IMessageSink _diagnosticMessageSink;

    public SkippableFactDiscoverer(IMessageSink diagnosticMessageSink)
    {
        _diagnosticMessageSink = diagnosticMessageSink;
    }

    public IEnumerable<IXunitTestCase> Discover(
        ITestFrameworkDiscoveryOptions discoveryOptions,
        ITestMethod testMethod,
        IAttributeInfo factAttribute)
    {
        if (testMethod.Method.GetParameters().Any())
        {
            yield return new ExecutionErrorTestCase(
                _diagnosticMessageSink,
                discoveryOptions.MethodDisplayOrDefault(),
                discoveryOptions.MethodDisplayOptionsOrDefault(),
                testMethod,
                "[SkippableFact] methods are not allowed to have parameters.");
            yield break;
        }

        if (testMethod.Method.IsGenericMethodDefinition)
        {
            yield return new ExecutionErrorTestCase(
                _diagnosticMessageSink,
                discoveryOptions.MethodDisplayOrDefault(),
                discoveryOptions.MethodDisplayOptionsOrDefault(),
                testMethod,
                "[SkippableFact] methods are not allowed to be generic.");
            yield break;
        }

        yield return new SkippableFactTestCase(
            _diagnosticMessageSink,
            discoveryOptions.MethodDisplayOrDefault(),
            discoveryOptions.MethodDisplayOptionsOrDefault(),
            testMethod);
    }
}

public sealed class SkippableFactTestCase : XunitTestCase
{
    [EditorBrowsable(EditorBrowsableState.Never)]
    [Obsolete("Called by the de-serializer; should only be called by deriving classes for de-serialization purposes")]
    public SkippableFactTestCase()
    {
    }

    public SkippableFactTestCase(
        IMessageSink diagnosticMessageSink,
        TestMethodDisplay defaultMethodDisplay,
        TestMethodDisplayOptions defaultMethodDisplayOptions,
        ITestMethod testMethod,
        object[]? testMethodArguments = null)
        : base(
            diagnosticMessageSink,
            defaultMethodDisplay,
            defaultMethodDisplayOptions,
            testMethod,
            testMethodArguments)
    {
    }

    public override async Task<RunSummary> RunAsync(
        IMessageSink diagnosticMessageSink,
        IMessageBus messageBus,
        object[] constructorArguments,
        ExceptionAggregator aggregator,
        CancellationTokenSource cancellationTokenSource)
    {
        var skippingMessageBus = new SkippingMessageBus(messageBus);
        var result = await base.RunAsync(
            diagnosticMessageSink,
            skippingMessageBus,
            constructorArguments,
            aggregator,
            cancellationTokenSource);

        if (skippingMessageBus.DynamicallySkippedTestCount > 0)
        {
            result.Failed -= skippingMessageBus.DynamicallySkippedTestCount;
            result.Skipped += skippingMessageBus.DynamicallySkippedTestCount;
        }

        return result;
    }

    private sealed class SkippingMessageBus : IMessageBus
    {
        private static readonly string SkipExceptionFullName = typeof(TestSkipException).FullName!;
        private readonly IMessageBus _inner;

        internal SkippingMessageBus(IMessageBus inner)
        {
            _inner = inner;
        }

        internal int DynamicallySkippedTestCount { get; private set; }

        public void Dispose()
        {
            // Do not dispose _inner; it is owned by the test framework runner.
        }

        public bool QueueMessage(IMessageSinkMessage message)
        {
            if (message is ITestFailed testFailed
                && testFailed.ExceptionTypes.Length > 0
                && string.Equals(testFailed.ExceptionTypes[0], SkipExceptionFullName, StringComparison.Ordinal))
            {
                DynamicallySkippedTestCount++;
                var reason = testFailed.Messages.Length > 0 && !string.IsNullOrWhiteSpace(testFailed.Messages[0])
                    ? testFailed.Messages[0]
                    : "Test skipped dynamically.";
                return _inner.QueueMessage(new TestSkipped(testFailed.Test, reason));
            }

            return _inner.QueueMessage(message);
        }
    }
}
