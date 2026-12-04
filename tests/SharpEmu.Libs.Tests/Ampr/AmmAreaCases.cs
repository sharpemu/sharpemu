// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace SharpEmu.Libs.Tests.Ampr;

// A case of the AMM area needs its fixed host range, which other work in the test process (another test's memory, a
// device driver) can hold. Such a case reports as skipped, not passed: AmmHarness.RequireArea throws
// AmmAreaUnavailableException, and these attributes report that failure as a skip.
[XunitTestCaseDiscoverer("SharpEmu.Libs.Tests.Ampr.AmmFactDiscoverer", "SharpEmu.Libs.Tests")]
public sealed class AmmFactAttribute : FactAttribute
{
}

[XunitTestCaseDiscoverer("SharpEmu.Libs.Tests.Ampr.AmmTheoryDiscoverer", "SharpEmu.Libs.Tests")]
public sealed class AmmTheoryAttribute : TheoryAttribute
{
}

public sealed class AmmAreaUnavailableException() : Exception("The AMM area could not be reserved in this test process.");

public sealed class AmmFactDiscoverer(IMessageSink diagnostics) : IXunitTestCaseDiscoverer
{
    public IEnumerable<IXunitTestCase> Discover(
        ITestFrameworkDiscoveryOptions options, ITestMethod method, IAttributeInfo attribute) =>
        [new AmmTestCase(diagnostics, options.MethodDisplayOrDefault(), options.MethodDisplayOptionsOrDefault(), method)];
}

public sealed class AmmTheoryDiscoverer(IMessageSink diagnostics) : TheoryDiscoverer(diagnostics)
{
    protected override IEnumerable<IXunitTestCase> CreateTestCasesForDataRow(
        ITestFrameworkDiscoveryOptions options, ITestMethod method, IAttributeInfo theory, object[] row) =>
        [new AmmTestCase(DiagnosticMessageSink, options.MethodDisplayOrDefault(), options.MethodDisplayOptionsOrDefault(),
            method, row)];

    protected override IEnumerable<IXunitTestCase> CreateTestCasesForTheory(
        ITestFrameworkDiscoveryOptions options, ITestMethod method, IAttributeInfo theory) =>
        [new AmmTheoryTestCase(DiagnosticMessageSink, options.MethodDisplayOrDefault(),
            options.MethodDisplayOptionsOrDefault(), method)];
}

public sealed class AmmTestCase : XunitTestCase
{
    [Obsolete("Called by the de-serializer", error: true)]
    public AmmTestCase()
    {
    }

    public AmmTestCase(IMessageSink diagnostics, TestMethodDisplay display, TestMethodDisplayOptions displayOptions,
        ITestMethod method, object[]? arguments = null)
        : base(diagnostics, display, displayOptions, method, arguments)
    {
    }

    public override Task<RunSummary> RunAsync(IMessageSink diagnostics, IMessageBus bus, object[] arguments,
        ExceptionAggregator aggregator, CancellationTokenSource cancellation) =>
        AmmSkips.RunAsync(bus, skipping => base.RunAsync(diagnostics, skipping, arguments, aggregator, cancellation));
}

public sealed class AmmTheoryTestCase : XunitTheoryTestCase
{
    [Obsolete("Called by the de-serializer", error: true)]
    public AmmTheoryTestCase()
    {
    }

    public AmmTheoryTestCase(IMessageSink diagnostics, TestMethodDisplay display, TestMethodDisplayOptions displayOptions,
        ITestMethod method)
        : base(diagnostics, display, displayOptions, method)
    {
    }

    public override Task<RunSummary> RunAsync(IMessageSink diagnostics, IMessageBus bus, object[] arguments,
        ExceptionAggregator aggregator, CancellationTokenSource cancellation) =>
        AmmSkips.RunAsync(bus, skipping => base.RunAsync(diagnostics, skipping, arguments, aggregator, cancellation));
}

internal static class AmmSkips
{
    public static async Task<RunSummary> RunAsync(IMessageBus bus, Func<IMessageBus, Task<RunSummary>> run)
    {
        var skipping = new SkippingBus(bus);
        var summary = await run(skipping);
        summary.Failed -= skipping.Skipped;
        summary.Skipped += skipping.Skipped;
        return summary;
    }

    // Passes every message on, and a failure from an unavailable AMM area as a skip.
    private sealed class SkippingBus(IMessageBus inner) : IMessageBus
    {
        public int Skipped;

        public bool QueueMessage(IMessageSinkMessage message)
        {
            if (message is ITestFailed failed &&
                failed.ExceptionTypes.FirstOrDefault() == typeof(AmmAreaUnavailableException).FullName)
            {
                Skipped++;
                return inner.QueueMessage(new TestSkipped(failed.Test, failed.Messages.FirstOrDefault() ?? "AMM area unavailable"));
            }

            return inner.QueueMessage(message);
        }

        // The runner owns the bus it passed in.
        public void Dispose()
        {
        }
    }
}
