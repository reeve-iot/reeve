using System.Collections;
using AwesomeAssertions;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Reeve.PluginDev.Tests;

public sealed class ThirdPartyNoticesRtfTests : IDisposable
{
    private readonly string dir =
        Path.Combine(Path.GetTempPath(), "ThirdPartyNoticesRtfTests_" + Guid.NewGuid().ToString("N"));

    public ThirdPartyNoticesRtfTests() => Directory.CreateDirectory(dir);

    public void Dispose()
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    [Theory]
    [InlineData("{\\rtf1\\ansi Say \\u8220\\'93hi\\u8221\\'94.}", "Say \u201Chi\u201D.")]
    [InlineData("{\\rtf1\\ansi Say \\u8220?hi\\u8221?.}", "Say \u201Chi\u201D.")]
    [InlineData("{\\rtf1\\ansi\\uc2 Say \\u8220\\'93\\'93hi\\u8221\\'94\\'94.}", "Say \u201Chi\u201D.")]
    [InlineData("{\\rtf1\\ansi\\uc0 Say \\u8220 hi\\u8221.}", "Say \u201Chi\u201D.")]
    [InlineData("{\\rtf1\\ansi Say {\\uc2 \\u8220\\'93\\'93}hi\\u8221\\'94.}", "Say \u201Chi\u201D.")]
    [InlineData("{\\rtf1\\ansi Caf\\u233\\'e9.}", "Caf\u00E9.")]
    public void An_rtf_notice_prints_each_unicode_character_once_without_its_fallback(string rtf, string expected)
    {
        var notice = Path.Combine(dir, "ThirdPartyNotices.rtf");
        File.WriteAllText(notice, rtf);
        var output = Path.Combine(dir, "THIRD-PARTY-NOTICES.md");
        var engine = new RecordingBuildEngine();
        var task = new ReeveWriteThirdPartyNotices
        {
            BuildEngine = engine,
            Works = new ITaskItem[]
            {
                new TaskItem("Sample work", new Dictionary<string, string>
                {
                    ["Version"] = "1.0.0",
                    ["License"] = "MIT",
                    ["LicenseFile"] = notice,
                }),
            },
            LicenseTextDirectory = dir,
            Artefact = "sample",
            OutputFile = output,
        };

        task.Execute().Should().BeTrue(string.Join("; ", engine.Errors));

        File.ReadAllText(output).Should().Contain("~~~text\n" + expected + "\n~~~");
    }

    private sealed class RecordingBuildEngine : IBuildEngine
    {
        public List<string> Errors { get; } = new();

        public bool ContinueOnError => false;

        public int LineNumberOfTaskNode => 0;

        public int ColumnNumberOfTaskNode => 0;

        public string ProjectFileOfTaskNode => "";

        public bool BuildProjectFile(string projectFileName, string[] targetNames, IDictionary globalProperties, IDictionary targetOutputs) => false;

        public void LogCustomEvent(CustomBuildEventArgs e)
        {
        }

        public void LogErrorEvent(BuildErrorEventArgs e) => Errors.Add(e.Code + " " + e.Message);

        public void LogMessageEvent(BuildMessageEventArgs e)
        {
        }

        public void LogWarningEvent(BuildWarningEventArgs e)
        {
        }
    }
}
