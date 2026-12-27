using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using QuartzSupervisor.Dashboard;
using QuartzSupervisor.Dashboard.Services;
using Xunit;

namespace QuartzSupervisor.Tests;

public sealed class DisplayTests
{
    [Fact]
    public void Translated_templates_have_all_three_variants_and_the_same_arguments()
    {
        foreach (var (source, translations) in DashboardText.Catalog)
        {
            Assert.Equal(3, translations.Length);
            var expected = System.Text.CompositeFormat.Parse(source);
            foreach (var translation in translations)
            {
                Assert.False(string.IsNullOrWhiteSpace(translation));
                Assert.Equal(expected.MinimumArgumentCount, System.Text.CompositeFormat.Parse(translation).MinimumArgumentCount);
            }
        }
    }

    [Fact]
    public void Brand_paths_and_colors_are_constrained_to_safe_formats()
    {
        var services = new ServiceCollection();
        foreach (var path in new[] { "//other.example", "/a/../b", "/a\\c", "data:image/svg+xml,...", "https://other.invalid/img.svg", "javascript:void(0)", "/%2E%2E/a" })
            Assert.Throws<ArgumentException>(() => services.AddQuartzSupervisor(o => o.Branding(b => b.Logo = path)));
        foreach (var color in new[] { "red", "#0f00000", "#000000;", "#12345<", "#23" })
            Assert.Throws<ArgumentException>(() => services.AddQuartzSupervisor(o => o.Branding(b => b.PrimaryColor = color)));
        Assert.Throws<ArgumentException>(() => services.AddQuartzSupervisor(o => o.Branding(b => b.Links.Add("return", "javascript:void(0)"))));
        Assert.Throws<ArgumentException>(() => services.AddQuartzSupervisor(o => o.Branding(b => b.Language = "unknown")));
        services.AddQuartzSupervisor(o => o.Branding(b =>
        {
            b.Logo = "/images/logo.png";
            b.Favicon = "/icons/jobs.svg";
            b.Links.Add("Back", "/");
            b.Links.Add("Help", "https://n8.lu/apps/quartz-supervisor/");
            b.PrimaryColor = "#6d5acc";
            b.Language = "lb";
        }));
    }

    [Fact]
    public void Derived_text_and_button_colors_preserve_readability_in_both_themes()
    {
        static double Linear(double channel) => channel <= .04045 ? channel / 12.92 : Math.Pow((channel + .055) / 1.055, 2.4);
        static double Luminance(byte[] rgb) => .2126 * Linear(rgb[0] / 255d) + .7152 * Linear(rgb[1] / 255d) + .0722 * Linear(rgb[2] / 255d);
        var random = new Random(1984);
        for (int i = 0; i <= 1000; i++)
        {
            byte[] color = [(byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256)];
            foreach (var dark in new[] { true, false })
            {
                var foreground = DashboardBranding.AccessibleColor(color, dark);
                Assert.True(uint.TryParse(foreground.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _));
                var fg = Luminance(Convert.FromHexString(foreground.AsSpan(1)));
                var bg = Luminance(Convert.FromHexString(dark ? "1B2631" : "ECEEEA"));
                Assert.True((Math.Max(fg, bg) + .05) / (Math.Min(fg, bg) + .05) >= 4.5);
            }
        }
    }
}
