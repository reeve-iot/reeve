using OpenQA.Selenium;
using OpenQA.Selenium.Appium;

namespace Reeve.Mobile.UiTests;

public sealed class ShellSmokeTests(AppiumFixture fixture) : IClassFixture<AppiumFixture>
{
    private static readonly string[] Tabs = ["TabHome", "TabDevices", "TabMap", "TabSettings"];

    [RequiresDeviceFact]
    public void EveryTabIsReachableAndSelectsWhenTapped()
    {
        var driver = fixture.Driver;

        foreach (var tab in Tabs)
        {
            driver.FindElement(MobileBy.Id(tab)).Click();

            var deadline = DateTime.UtcNow.AddSeconds(10);
            var selected = false;
            while (DateTime.UtcNow < deadline)
            {
                if (driver.FindElements(MobileBy.Id($"{tab}Pill")).Count > 0)
                {
                    selected = true;
                    break;
                }

                Thread.Sleep(250);
            }

            Assert.True(
                selected,
                $"tapping '{tab}' should select it — the selection pill for {tab} never appeared");
        }
    }

    [RequiresDeviceFact]
    public void EveryTabTargetMeetsTheMinimumTouchSize()
    {
        var driver = fixture.Driver;
        var density = GetDisplayDensity(driver);

        foreach (var tab in Tabs)
        {
            var size = driver.FindElement(MobileBy.Id(tab)).Size;
            var widthDp = size.Width / density;
            var heightDp = size.Height / density;

            Assert.True(
                widthDp >= 48 && heightDp >= 48,
                $"'{tab}' renders {widthDp:F1}x{heightDp:F1} dp; the minimum touch target is 48x48 dp");
        }
    }

    private static double GetDisplayDensity(IWebDriver driver)
    {
        var raw = ((IJavaScriptExecutor)driver).ExecuteScript("mobile: deviceInfo");
        if (raw is Dictionary<string, object> info
            && info.TryGetValue("displayDensity", out var density)
            && double.TryParse(density?.ToString(), out var parsed)
            && parsed > 0)
        {
            return parsed / 160.0;
        }

        throw new InvalidOperationException(
            "Could not read displayDensity from the device; refusing to assume one and measure dp against a guess.");
    }
}
