using System.Text.RegularExpressions;
using OpenQA.Selenium.Appium;
using OpenQA.Selenium.Appium.Android;

namespace Reeve.Mobile.UiTests;

public sealed partial class AppiumFixture : IDisposable
{
    public AndroidDriver Driver { get; }

    public AppiumFixture()
    {
        if (DeviceRequirements.UnmetReason() is { } reason)
        {
            throw new InvalidOperationException($"On-device preconditions are unmet: {reason}");
        }

        var options = new AppiumOptions
        {
            PlatformName = "Android",
            AutomationName = "UiAutomator2",
            App = DeviceRequirements.ApkPath,
        };

        options.AddAdditionalAppiumOption("appium:newCommandTimeout", 300);

        if (DeviceRequirements.DeviceUdid is { Length: > 0 } udid)
        {
            options.AddAdditionalAppiumOption("appium:udid", udid);
        }

        options.AddAdditionalAppiumOption("appium:fullReset", false);
        options.AddAdditionalAppiumOption("appium:noReset", true);
        ClearAppData();

        options.AddAdditionalAppiumOption("appium:autoGrantPermissions", true);

        options.AddAdditionalAppiumOption("appium:appWaitDuration", 60_000);

        options.AddAdditionalAppiumOption("appium:androidInstallTimeout", 300_000);

        Driver = new AndroidDriver(new Uri(DeviceRequirements.AppiumUrl), options, TimeSpan.FromMinutes(6));

        EnsureScreenIsUsable(Driver);
        SignIn(Driver);
    }

    private static void SignIn(AndroidDriver driver)
    {
        EnsureBackendIsReachable();

        Fill(driver, "LoginServerUrl", DeviceRequirements.ServerUrl);
        Fill(driver, "LoginUserName", DeviceRequirements.UserName!);
        Fill(driver, "LoginPassword", DeviceRequirements.Password!);

        driver.FindElement(MobileBy.Id("LoginSubmit")).Click();

        var deadline = DateTime.UtcNow.AddSeconds(45);
        while (DateTime.UtcNow < deadline)
        {
            if (driver.FindElements(MobileBy.Id("TabHome")).Count > 0)
            {
                return;
            }

            Thread.Sleep(500);
        }

        throw new InvalidOperationException(
            $"Signed in as '{DeviceRequirements.UserName}' against {DeviceRequirements.ServerUrl} but the shell "
          + "never appeared. Check the credentials and that the backend is reachable FROM THE PHONE.");
    }

    private static void Fill(AndroidDriver driver, string automationId, string value)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (true)
        {
            var field = driver.FindElements(MobileBy.Id(automationId)).FirstOrDefault();
            if (field is not null)
            {
                try
                {
                    field.Clear();
                    field.SendKeys(value);
                    return;
                }
                catch (OpenQA.Selenium.StaleElementReferenceException) when (DateTime.UtcNow < deadline)
                {
                }
            }
            else if (DateTime.UtcNow >= deadline)
            {
                throw new InvalidOperationException(
                    $"No element with id '{automationId}' after 20 s. Present on screen: "
                  + $"[{string.Join(", ", VisibleAccessibilityIds(driver))}]");
            }

            Thread.Sleep(250);
        }
    }

    private static IEnumerable<string> VisibleAccessibilityIds(AndroidDriver driver)
    {
        var matches = AccessibilityAttribute().Matches(driver.PageSource);
        return matches.Select(match => match.Groups[1].Value).Distinct().Take(40);
    }

    private static void EnsureBackendIsReachable()
    {
        var port = DeviceRequirements.ServerPort;
        Adb($"reverse tcp:{port} tcp:{port}", mustSucceed: true);
    }

    private static void ClearAppData()
    {
        Adb($"shell pm clear {DeviceRequirements.PackageName}", mustSucceed: false);
        GrantRuntimePermissions();
    }

    private static void GrantRuntimePermissions()
    {
        var dump = AdbOutput($"shell dumpsys package {DeviceRequirements.PackageName}");
        var permissions = GrantedPermission()
            .Matches(dump)
            .Select(match => match.Groups[1].Value)
            .Distinct();

        foreach (var permission in permissions)
        {
            Adb($"shell pm grant {DeviceRequirements.PackageName} {permission}", mustSucceed: false);
        }
    }

    private static string AdbOutput(string command)
    {
        var arguments = DeviceRequirements.DeviceUdid is { Length: > 0 } udid ? $"-s {udid} {command}" : command;
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "adb",
            Arguments = arguments,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        }) ?? throw new InvalidOperationException("Could not run `adb` — it must be on PATH for this harness.");

        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit(30_000);
        return output;
    }

    private static void Adb(string command, bool mustSucceed)
    {
        var arguments = DeviceRequirements.DeviceUdid is { Length: > 0 } udid
            ? $"-s {udid} {command}"
            : command;

        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "adb",
            Arguments = arguments,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        });

        if (process is null)
        {
            throw new InvalidOperationException("Could not run `adb` — it must be on PATH for this harness.");
        }

        process.WaitForExit(30_000);
        if (mustSucceed && process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"`adb {arguments}` failed: {process.StandardError.ReadToEnd().Trim()}");
        }
    }

    private static void EnsureScreenIsUsable(AndroidDriver driver)
    {
        if (!driver.IsLocked())
        {
            return;
        }

        throw new InvalidOperationException(
            "The device screen is locked. Every element lookup would fail with a bare NoSuchElementException, "
          + "which is indistinguishable from an app that never rendered. Unlock the phone (and keep it awake "
          + "— `adb shell svc power stayon usb` helps) and run again.");
    }

    public void Dispose()
    {
        try
        {
            Driver.Quit();
        }
        catch
        {
        }

        Driver.Dispose();
    }

    [GeneratedRegex("(?:content-desc|resource-id|text)=\"([^\"]+)\"")]
    private static partial Regex AccessibilityAttribute();

    [GeneratedRegex(@"(android\.permission\.[A-Z_]+): granted=")]
    private static partial Regex GrantedPermission();
}
