using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Versioning;
using TabTaskExplorer.Kernel.Abstractions;
using TabTaskExplorer.Kernel.Models;
using TabTaskExplorer.Kernel.Services;
using TabTaskExplorer.Platform.Windows;
using Xunit;

namespace TabTaskExplorer.Tests;

/// <summary>启动性能事件 XML、单位、排序与保守匹配测试；全部使用构造的脱敏数据。</summary>
[SupportedOSPlatform("windows")]
public class StartupImpactTests
{
    [Fact]
    public void ParseEventXml_ReadsExplicitFieldsAndMilliseconds()
    {
        const string xml = """
            <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
              <System>
                <EventRecordID>42</EventRecordID>
                <EventID>101</EventID>
                <TimeCreated SystemTime="2026-12-10T01:02:03.456Z" />
              </System>
              <EventData>
                <Data Name="Name">ContosoApp.exe</Data>
                <Data Name="FriendlyName">Contoso Application</Data>
                <Data Name="CompanyName">Contoso Ltd</Data>
                <Data Name="ProductName">Contoso Suite</Data>
                <Data Name="TotalTime">3456</Data>
                <Data Name="DegradationTime">1234</Data>
                <Data Name="Path">C:\Program Files\Contoso\ContosoApp.exe</Data>
                <Data Name="CpuTime100ns">250000</Data>
                <Data Name="DiskTimeMs">37</Data>
                <Data Name="SensitiveUnrelatedField">must-not-be-copied-to-summary</Data>
              </EventData>
            </Event>
            """;

        StartupImpactInfo? impact = WindowsStartupImpactProvider.ParseEventXml(xml);

        Assert.NotNull(impact);
        Assert.Equal(101, impact!.EventId);
        Assert.Equal(42, impact.EventRecordId);
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 1, 2, 3, 456, TimeSpan.Zero), impact.Timestamp);
        Assert.Equal("ContosoApp.exe", impact.Name);
        Assert.Equal("Contoso Application", impact.FriendlyName);
        Assert.Equal("Contoso Ltd", impact.Publisher);
        Assert.Equal("Contoso Suite", impact.ProductName);
        Assert.Equal(@"C:\Program Files\Contoso\ContosoApp.exe", impact.ExecutablePath);
        Assert.Equal(3456, impact.TotalMilliseconds);
        Assert.Equal(1234, impact.DegradationMilliseconds);
        Assert.Equal(25, impact.CpuMilliseconds);
        Assert.Equal(37, impact.DiskMilliseconds);
        Assert.Contains("CompanyName=Contoso Ltd", impact.RawEventSummary);
        Assert.DoesNotContain("must-not-be-copied-to-summary", impact.RawEventSummary);
    }

    [Fact]
    public void ParseEventXml_MissingDurationsStayNullAndZeroIsKeptOnlyWhenExplicit()
    {
        const string xml = """
            <Event><System><EventID>103</EventID><TimeCreated SystemTime="2026-12-10T01:02:03Z" /></System>
            <EventData><Data Name="Name">ExampleService</Data><Data Name="TotalTime" /></EventData></Event>
            """;

        StartupImpactInfo? impact = WindowsStartupImpactProvider.ParseEventXml(xml);

        Assert.NotNull(impact);
        Assert.Null(impact!.TotalMilliseconds);
        Assert.Null(impact.DegradationMilliseconds);
        Assert.Null(impact.DiskMilliseconds);
        Assert.Null(impact.CpuMilliseconds);
        Assert.Null(impact.Publisher);

        const string explicitZero = """
            <Event><System><EventID>101</EventID></System>
            <EventData><Data Name="Name">a.exe</Data><Data Name="TotalTime">0</Data></EventData></Event>
            """;
        Assert.Equal(0, WindowsStartupImpactProvider.ParseEventXml(explicitZero)!.TotalMilliseconds);
    }

    [Theory]
    [InlineData("TotalTime", "1234", 1234d)]
    [InlineData("BootTime", "41234", 41234d)]
    [InlineData("CpuTime100ns", "1000000", 100d)]
    [InlineData("DiskTimeMicroseconds", "2500", 2.5d)]
    [InlineData("CpuTimeSeconds", "1.25", 1250d)]
    [InlineData("TotalTime", "-1", null)]
    [InlineData("TotalTime", "not-a-number", null)]
    [InlineData("TotalTime", "", null)]
    [InlineData("CpuUsage", "25", null)]
    [InlineData("DiskUsage", "100", null)]
    [InlineData("ThreadTime", "1000", null)]
    public void ConvertDurationToMilliseconds_UsesOnlyExplicitUnits(string field, string raw, double? expected)
    {
        Assert.Equal(expected, WindowsStartupImpactProvider.ConvertDurationToMilliseconds(field, raw));
    }

    [Fact]
    public void ParseEventsXml_SortsByTimestampThenRecordIdAndSkipsUnsupportedEvents()
    {
        const string xml = """
            <Events>
              <Event><System><EventRecordID>1</EventRecordID><EventID>101</EventID>
                <TimeCreated SystemTime="2026-12-09T01:00:00Z" /></System>
                <EventData><Data Name="Path">C:\Apps\old.exe</Data><Data Name="TotalTime">10</Data></EventData></Event>
              <Event><System><EventRecordID>3</EventRecordID><EventID>101</EventID>
                <TimeCreated SystemTime="2026-12-10T01:00:00Z" /></System>
                <EventData><Data Name="Path">C:\Apps\new.exe</Data><Data Name="TotalTime">20</Data></EventData></Event>
              <Event><System><EventRecordID>2</EventRecordID><EventID>101</EventID>
                <TimeCreated SystemTime="2026-12-10T01:00:00Z" /></System>
                <EventData><Data Name="Path">C:\Apps\newer-record.exe</Data></EventData></Event>
              <Event><System><EventID>201</EventID></System><EventData /></Event>
            </Events>
            """;

        IReadOnlyList<StartupImpactInfo> events = WindowsStartupImpactProvider.ParseEventsXml(xml);

        Assert.Equal(3, events.Count);
        Assert.Equal(3, events[0].EventRecordId);
        Assert.Equal(2, events[1].EventRecordId);
        Assert.Equal(1, events[2].EventRecordId);
    }

    [Fact]
    public void ParseEventsXml_MalformedDocumentReturnsEmpty()
    {
        Assert.Empty(WindowsStartupImpactProvider.ParseEventsXml("<Events><Event>"));
        Assert.Null(WindowsStartupImpactProvider.ParseEventXml(" "));
    }

    [Fact]
    public void Match_UniqueFullPath_FoldsHistoricalEventsAndUsesNewest()
    {
        StartupItem item = CreateItem(@"C:\Program Files\Contoso\app.exe", "/background");
        List<StartupImpactInfo> events = new()
        {
            CreateEvent(101, @"C:\Program Files\Contoso\app.exe", total: 900, time: "2026-12-01T00:00:00Z"),
            CreateEvent(101, @"C:\Program Files\Contoso\app.exe", total: 2400, time: "2026-12-10T00:00:00Z"),
        };

        StartupImpactMatch match = StartupImpactMatcher.Match(item, events);

        Assert.Equal(StartupImpactMatchKind.Exact, match.Kind);
        Assert.True(match.IsExact);
        Assert.NotNull(match.Impact);
        Assert.Equal(2400, match.Impact!.TotalMilliseconds);
        Assert.Single(match.Candidates);
        Assert.Equal(0.98, match.Impact.MatchConfidence);
        Assert.False(string.IsNullOrWhiteSpace(match.Impact.MatchMethod));
    }

    [Fact]
    public void Match_SameFileNameWithoutFullPaths_IsPossibleAndAmbiguous()
    {
        StartupItem item = CreateItem("ContosoApp.exe", string.Empty);
        List<StartupImpactInfo> events = new()
        {
            CreateEvent(101, @"C:\Program Files\One\ContosoApp.exe", total: 100, time: "2026-12-10T00:00:00Z"),
            CreateEvent(101, @"C:\Program Files\Two\ContosoApp.exe", total: 300, time: "2026-12-09T00:00:00Z"),
        };

        StartupImpactMatch match = StartupImpactMatcher.Match(item, events);

        Assert.Equal(StartupImpactMatchKind.Ambiguous, match.Kind);
        Assert.Null(match.Impact);
        Assert.Equal(2, match.Candidates.Count);
        Assert.True(match.IsPossible);
        Assert.Contains("可能对应", match.Reason);
    }

    [Fact]
    public void Match_DifferentFullPathsAreNotForcedToSameStartupItem()
    {
        StartupItem item = CreateItem(@"C:\Program Files\One\app.exe", string.Empty);
        List<StartupImpactInfo> events = new()
        {
            CreateEvent(101, @"C:\Program Files\Two\app.exe", total: 300, time: "2026-12-10T00:00:00Z"),
        };

        StartupImpactMatch match = StartupImpactMatcher.Match(item, events);

        Assert.Equal(StartupImpactMatchKind.None, match.Kind);
        Assert.Null(match.Impact);
    }

    [Fact]
    public void Match_NoEvent_ReturnsNoMatchRatherThanZero()
    {
        StartupItem item = CreateItem(@"C:\Apps\missing.exe", string.Empty);

        StartupImpactMatch match = StartupImpactMatcher.Match(item, Array.Empty<StartupImpactInfo>());

        Assert.Equal(StartupImpactMatchKind.None, match.Kind);
        Assert.Null(match.Impact);
        Assert.Empty(match.Candidates);
    }

    [Fact]
    public void GetExecutablePath_WhenArgumentsAreSeparate_DoesNotSplitTargetSpaces()
    {
        string path = StartupImpactMatcher.GetExecutablePath(
            @"C:\Program Files\Contoso\launcher", "--agent");

        Assert.Equal(@"C:\Program Files\Contoso\launcher", path);
    }

    [Fact]
    public void Match_CommandLineConflict_DoesNotAssociate()
    {
        StartupItem item = CreateItem(@"C:\Apps\worker.exe", "--agent");
        StartupImpactInfo otherArguments = CreateEvent(
            101, @"C:\Apps\worker.exe", total: 800, time: "2026-12-10T00:00:00Z");
        otherArguments.CommandLine = @"C:\Apps\worker.exe --uninstall";

        StartupImpactMatch match = StartupImpactMatcher.Match(item, new[] { otherArguments });

        Assert.Equal(StartupImpactMatchKind.None, match.Kind);
        Assert.Null(match.Impact);
    }

    [Fact]
    public void Match_CommandLineConfirmation_WithoutBothFullPathsStaysPossible()
    {
        StartupItem item = CreateItem(@"C:\Apps\worker.exe", "--agent");
        StartupImpactInfo impact = CreateEvent(101, "worker.exe", total: 800, time: "2026-12-10T00:00:00Z");
        impact.ExecutablePath = string.Empty;
        impact.CommandLine = "\"worker.exe\" --agent";

        StartupImpactMatch match = StartupImpactMatcher.Match(item, new[] { impact });

        Assert.Equal(StartupImpactMatchKind.Probable, match.Kind);
        Assert.NotNull(match.Impact);
        Assert.Contains("可能对应", match.Reason);
    }

    [Fact]
    public void Match_ScheduledTaskPath_IsHighConfidence()
    {
        StartupItem item = CreateItem(@"C:\Apps\updater.exe", "/silent");
        item.Source = StartupItemSource.ScheduledTask;
        item.Id = @"task|\Contoso\Updater";
        item.Location = @"\Contoso\Updater";
        StartupImpactInfo impact = CreateEvent(101, @"C:\Apps\updater.exe", total: 800, time: "2026-12-10T00:00:00Z");
        impact.TaskPath = @"\Contoso\Updater";

        StartupImpactMatch match = StartupImpactMatcher.Match(item, new[] { impact });

        Assert.Equal(StartupImpactMatchKind.Exact, match.Kind);
        Assert.Equal(0.99, match.Impact!.MatchConfidence);
        Assert.Contains("计划任务", match.Impact.MatchMethod);
    }

    [Fact]
    public void Match_ServiceName_IsHighConfidenceOnlyForServiceEvents()
    {
        StartupItem service = CreateItem(@"C:\Windows\System32\example-service.exe", string.Empty);
        service.Source = StartupItemSource.Service;
        service.Id = "service|ExampleSvc";
        service.Location = "ExampleSvc";
        StartupImpactInfo serviceEvent = CreateEvent(103, "ExampleSvc", total: 1500, time: "2026-12-10T00:00:00Z");
        serviceEvent.ExecutablePath = string.Empty;

        StartupImpactMatch match = StartupImpactMatcher.Match(service, new[] { serviceEvent });

        Assert.Equal(StartupImpactMatchKind.Exact, match.Kind);
        Assert.Contains("服务名", match.Impact!.MatchMethod);

        StartupImpactInfo applicationEvent = CreateEvent(101, "ExampleSvc", total: 1500, time: "2026-12-10T00:00:00Z");
        applicationEvent.ExecutablePath = string.Empty;
        Assert.Equal(StartupImpactMatchKind.None,
            StartupImpactMatcher.Match(service, new[] { applicationEvent }).Kind);
    }

    [Fact]
    public void Match_DifferentExplicitTaskPath_DoesNotFallBackToSharedExecutablePath()
    {
        StartupItem item = CreateItem(@"C:\Apps\updater.exe", "/silent");
        item.Source = StartupItemSource.ScheduledTask;
        item.Id = @"task|\Contoso\UpdaterA";
        item.Location = @"\Contoso\UpdaterA";
        StartupImpactInfo impact = CreateEvent(101, @"C:\Apps\updater.exe", total: 800, time: "2026-12-10T00:00:00Z");
        impact.TaskPath = @"\Contoso\UpdaterB";

        StartupImpactMatch match = StartupImpactMatcher.Match(item, new[] { impact });

        Assert.Equal(StartupImpactMatchKind.None, match.Kind);
    }

    [Fact]
    public void Match_SamePathDifferentArguments_CanStayExactWhenEventCommandLineIsKnown()
    {
        StartupItem first = CreateItem(@"C:\Apps\shared.exe", "--agent", "run|HKCU|Run|Agent");
        StartupItem second = CreateItem(@"C:\Apps\shared.exe", "--update", "run|HKCU|Run|Update");
        StartupImpactInfo impact = CreateEvent(101, @"C:\Apps\shared.exe", total: 500, time: "2026-12-10T00:00:00Z");
        impact.CommandLine = "\"C:\\Apps\\shared.exe\" --agent";

        StartupImpactMatch match = StartupImpactMatcher.Match(first, new[] { impact }, new[] { first, second });

        Assert.Equal(StartupImpactMatchKind.Exact, match.Kind);
        Assert.NotNull(match.Impact);
    }

    [Fact]
    public void Match_SameExecutableForMultipleStartupItems_BecomesAmbiguousWithoutCommandLine()
    {
        StartupItem first = CreateItem(@"C:\Apps\shared.exe", string.Empty, "run|HKCU|Run|First");
        StartupItem second = CreateItem(@"C:\Apps\shared.exe", string.Empty, "run|HKCU|Run|Second");
        StartupImpactInfo impact = CreateEvent(101, @"C:\Apps\shared.exe", total: 500, time: "2026-12-10T00:00:00Z");

        StartupImpactMatch match = StartupImpactMatcher.Match(first, new[] { impact }, new[] { first, second });

        Assert.Equal(StartupImpactMatchKind.Ambiguous, match.Kind);
        Assert.Null(match.Impact);
        Assert.Contains("同一可执行路径", match.Reason);
    }

    [Fact]
    public void Match_BootSummaryAndDriverEvents_AreNotAssociatedWithApplication()
    {
        StartupItem item = CreateItem(@"C:\Apps\app.exe", string.Empty);
        StartupImpactInfo boot = CreateEvent(100, string.Empty, total: 41234, time: "2026-12-10T00:00:00Z");
        StartupImpactInfo driver = CreateEvent(102, @"C:\Apps\app.exe", total: 900, time: "2026-12-10T00:00:00Z");

        StartupImpactMatch match = StartupImpactMatcher.Match(item, new[] { boot, driver });

        Assert.Equal(StartupImpactMatchKind.None, match.Kind);
    }

    [Fact]
    public void NullProvider_ReturnsUnsupportedWithoutFakeZero()
    {
        StartupImpactReadResult result = new NullStartupImpactProvider().ReadRecent();

        Assert.Equal(StartupImpactReadStatus.Unsupported, result.Status);
        Assert.False(result.HasEvents);
        Assert.Empty(result.Events);
        Assert.False(string.IsNullOrWhiteSpace(result.Message));
    }

    private static StartupItem CreateItem(string command, string arguments, string? id = null)
    {
        return new StartupItem
        {
            Id = id ?? "run|HKCU|Software\\Test|App",
            Name = "App",
            Command = command,
            Arguments = arguments,
            Location = "HKCU\\Software\\Test",
            Source = StartupItemSource.RegistryRun,
        };
    }

    private static StartupImpactInfo CreateEvent(
        int eventId,
        string pathOrName,
        double total,
        string time)
    {
        bool pathLike = pathOrName.Contains('\\') || pathOrName.Contains('/');
        return new StartupImpactInfo
        {
            EventId = eventId,
            Timestamp = DateTimeOffset.Parse(time, System.Globalization.CultureInfo.InvariantCulture),
            Name = System.IO.Path.GetFileName(pathOrName),
            ExecutablePath = pathLike ? pathOrName : string.Empty,
            TotalMilliseconds = total,
            DegradationMilliseconds = Math.Max(0, total - 100),
        };
    }
}
