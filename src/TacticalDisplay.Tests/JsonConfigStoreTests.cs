using System.Text.Json;
using TacticalDisplay.Core.Config;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class JsonConfigStoreTests
{
    [Fact]
    public void LoadDisplaySettings_WhenJsonIsInvalid_ReplacesWithDefaults()
    {
        var directory = CreateTempDirectory();
        var path = Path.Combine(directory, "display.json");
        File.WriteAllText(path, "{ invalid json");

        var store = new JsonConfigStore(directory);

        var settings = store.LoadDisplaySettings();

        Assert.Equal("Demo", settings.DataSourceMode);
        Assert.Equal(40, settings.SelectedRangeNm);

        var reloaded = JsonSerializer.Deserialize<TacticalDisplaySettings>(File.ReadAllText(path));
        Assert.NotNull(reloaded);
        Assert.Equal("Demo", reloaded!.DataSourceMode);
        Assert.Equal(40, reloaded.SelectedRangeNm);
        Assert.Single(Directory.GetFiles(directory, "display.json.corrupt-*"));
    }

    [Fact]
    public void LoadDisplaySettings_WhenValuesAreInvalid_ReplacesWithDefaults()
    {
        var directory = CreateTempDirectory();
        var path = Path.Combine(directory, "display.json");
        File.WriteAllText(path, """
        {
          "selectedRangeNm": 999,
          "rangeScaleOptionsNm": [10, 20, 40],
          "renderRateFps": 0
        }
        """);

        var store = new JsonConfigStore(directory);

        var settings = store.LoadDisplaySettings();

        Assert.Equal(40, settings.SelectedRangeNm);
        Assert.Equal(24, settings.RenderRateFps);
        Assert.Single(Directory.GetFiles(directory, "display.json.corrupt-*"));
    }

    [Fact]
    public void LoadDisplaySettings_WhenUsingDefaults_IncludesFinlandAndEstoniaLara()
    {
        var directory = CreateTempDirectory();
        var store = new JsonConfigStore(directory);

        var settings = store.LoadDisplaySettings();

        Assert.Equal(["efin", "eett"], settings.AirspaceFirCodes);
        Assert.Contains("https://lara-backend.lusep.fi/data/reservations/efin.json", settings.AirspaceActivationUrls);
        Assert.Contains("https://lara-backend.lusep.fi/data/reservations/eett.json", settings.AirspaceActivationUrls);
    }

    [Theory]
    [InlineData("{}", "Yellow", "Blue")]
    [InlineData("{\"ActiveAirspaceColor\":\"violet\",\"AtcColor\":\"Green\"}", "Violet", "Green")]
    [InlineData("{\"ActiveAirspaceColor\":\"Red\",\"AtcColor\":null}", "Yellow", "Blue")]
    public void LoadDisplaySettings_UnknownMapColorsGiveTheDefaults(string json, string active, string atc)
    {
        var directory = CreateTempDirectory();
        File.WriteAllText(Path.Combine(directory, "display.json"), json);

        var settings = new JsonConfigStore(directory).LoadDisplaySettings();

        Assert.Equal((active, "Yellow", atc), (MapColors.Active(settings).Name, MapColors.Upcoming(settings).Name, MapColors.Atc(settings).Name));
    }

    [Theory]
    [InlineData("#ff8040", "Yellow")]
    [InlineData("#FF0000", "Yellow")]
    [InlineData("#101820", "Yellow")]
    [InlineData("#12", "Yellow")]
    [InlineData("#GG8000", "Yellow")]
    [InlineData("#c0ff20", "#C0FF20")]
    [InlineData("#FFF0F0", "#FFF0F0")]
    public void MapColors_ReadsOwnColorsButNoneThatLooksLikeDangerOrIsTooDark(string setting, string expected) =>
        Assert.Equal(expected, MapColors.Active(new TacticalDisplaySettings { ActiveAirspaceColor = setting }).Name);

    /// <summary>Whatever the sliders give must still be there after a restart.</summary>
    [Fact]
    public void MapColors_EverySliderPositionIsKept()
    {
        for (var hue = 0; hue <= 360; hue += 2)
            for (var strength = 0; strength <= 20; strength++)
                for (var brightness = 10; brightness <= 20; brightness++)
                {
                    var color = MapColors.CreateCustom(hue, strength / 20.0, brightness / 20.0);
                    Assert.Equal(color, MapColors.Atc(new TacticalDisplaySettings { AtcColor = color.Name }));
                }

        Assert.Equal("#00FF00", MapColors.CreateCustom(120, 1, 1).Name);
        Assert.Equal((210, 0.5, 1.0), Round(MapColors.Describe(MapColors.CreateCustom(210, 0.5, 1))));

        static (double, double, double) Round((double Hue, double Strength, double Brightness) color) =>
            (Math.Round(color.Hue), Math.Round(color.Strength, 1), Math.Round(color.Brightness, 1));
    }

    /// <summary>Red means the ADIZ and danger, so none of the choices may look like it.</summary>
    [Fact]
    public void NoMapColorLooksRed() => Assert.All(MapColors.All, color => Assert.True(color.Green >= 150));

    [Fact]
    public void LoadDisplaySettings_OldConfigDefaultsUpcomingBookingsToOff()
    {
        var directory = CreateTempDirectory();
        File.WriteAllText(Path.Combine(directory, "display.json"), "{\"ShowAirspaceBoundaries\":true}");

        var settings = new JsonConfigStore(directory).LoadDisplaySettings();

        Assert.False(settings.ShowUpcomingAirspaceBookings);
    }

    [Fact]
    public void LoadDisplaySettings_WhenSingleAirspaceFirIsConfigured_PreservesRegionSelection()
    {
        var directory = CreateTempDirectory();
        var path = Path.Combine(directory, "display.json");
        File.WriteAllText(path, """
        {
          "RangeScaleOptionsNm": [10, 20, 40],
          "SelectedRangeNm": 40,
          "XPlane12ApiBaseUrl": "http://localhost:8086/",
          "VatsimDataFeedUrl": "https://data.vatsim.net/v3/vatsim-data.json",
          "AirspaceFirCode": "efin",
          "AirspaceFirCodes": ["efin"],
          "AirspaceDataBaseUrl": "https://raw.githubusercontent.com/ottotuhkunen/virtual-lara-airspace-data/main/data",
          "AirspaceActivationUrl": "https://lara-backend.lusep.fi/data/reservations/efin.json",
          "RenderRateFps": 24,
          "PollRateHz": 8,
          "StaleSeconds": 4,
          "RemoveAfterSeconds": 12,
          "MinTrackedAltitudeFt": 200,
          "WindowWidth": 1280,
          "WindowHeight": 840,
          "TargetSymbolScale": 1,
          "VatsimCallsignRefreshSeconds": 15,
          "TrailLengthSamples": 90,
          "KneepadPages": [
            { "ContentMode": "Empty" }
          ],
          "Hotkeys": []
        }
        """);

        var store = new JsonConfigStore(directory);

        var settings = store.LoadDisplaySettings();

        Assert.Equal(["efin"], settings.AirspaceFirCodes);
    }

    [Theory]
    [InlineData(200, 0)]
    [InlineData(0, 0)]
    [InlineData(350, 350)]
    public void LoadDisplaySettings_MigratesOnlyTheOldMinimumTrackedAltitude(double savedMinimum, double expectedMinimum)
    {
        var directory = CreateTempDirectory();
        var path = Path.Combine(directory, "display.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            minTrackedAltitudeFt = savedMinimum,
            MaxTrackedAltitudeFt = 25000,
            SelectedRangeNm = 20,
            Declutter = true,
            FutureSetting = "keep"
        }));
        var store = new JsonConfigStore(directory);

        var settings = store.LoadDisplaySettings();

        Assert.Equal(expectedMinimum, settings.MinTrackedAltitudeFt);
        Assert.Equal(25000, settings.MaxTrackedAltitudeFt);
        Assert.Equal(20, settings.SelectedRangeNm);
        Assert.True(settings.Declutter);

        using var persisted = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal(expectedMinimum, persisted.RootElement.GetProperty("minTrackedAltitudeFt").GetDouble());
        Assert.Equal("keep", persisted.RootElement.GetProperty("FutureSetting").GetString());

        settings.MinTrackedAltitudeFt = 200;
        store.SaveDisplaySettings(settings);
        Assert.Equal(200, new JsonConfigStore(directory).LoadDisplaySettings().MinTrackedAltitudeFt);
    }

    [Fact]
    public void LoadManualTargetMetadata_WhenJsonIsInvalid_ReplacesWithEmptyMap()
    {
        var directory = CreateTempDirectory();
        var path = Path.Combine(directory, "manual-targets.json");
        File.WriteAllText(path, "[]");

        var store = new JsonConfigStore(directory);

        var metadata = store.LoadManualTargetMetadata();

        Assert.Empty(metadata);
        Assert.Equal("{}", File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(directory, "manual-targets.json.corrupt-*"));
    }

    [Fact]
    public void KneepadPdfAndItsPageAreKept()
    {
        var directory = CreateTempDirectory();
        File.WriteAllText(Path.Combine(directory, "display.json"), """
        { "KneepadPages": [ { "ContentMode": "Pdf", "PdfPath": "C:\\brief.pdf", "PdfPageNumber": 7 }, { "ContentMode": "Pdf", "PdfPath": null, "PdfPageNumber": -2 } ] }
        """);
        var pages = new JsonConfigStore(directory).LoadDisplaySettings().KneepadPages;
        Assert.Equal(("Pdf", "C:\\brief.pdf", 7), (pages[0].ContentMode, pages[0].PdfPath, pages[0].PdfPageNumber));
        Assert.Equal(("Pdf", "", 1), (pages[1].ContentMode, pages[1].PdfPath, pages[1].PdfPageNumber));
    }

    [Fact]
    public void LoadDisplaySettings_WhenOneValueIsInvalid_KeepsTheOthers()
    {
        var directory = CreateTempDirectory();
        var path = Path.Combine(directory, "display.json");
        File.WriteAllText(path, """
        {
          "DataSourceMode": "MSFS", "OwnCallsign": "VIPER11", "SelectedRangeNm": 20,
          "PollRateHz": "fast", "OrientationMode": 99, "StaleSeconds": -1, "MapOpacity": 0.3,
          "KneepadPages": [ { "ContentMode": "Mission", "MissionInformation": "Notes" }, null ], "Hotkeys": null
        }
        """);
        var store = new JsonConfigStore(directory);

        var settings = store.LoadDisplaySettings();

        Assert.Equal("MSFS", settings.DataSourceMode);
        Assert.Equal("VIPER11", settings.OwnCallsign);
        Assert.Equal(20, settings.SelectedRangeNm);
        Assert.Equal(0.3, settings.MapOpacity);
        Assert.Equal("Notes", Assert.Single(settings.KneepadPages).MissionInformation);
        Assert.Equal(10, settings.PollRateHz);
        Assert.Equal(ScopeOrientationMode.HeadingUp, settings.OrientationMode);
        Assert.Equal(4, settings.StaleSeconds);
        Assert.NotEmpty(settings.Hotkeys);
        Assert.Single(Directory.GetFiles(directory, "display.json.corrupt-*"));
        Assert.Contains("PollRateHz", store.LoadWarning);

        var again = new JsonConfigStore(directory);
        Assert.Equal("VIPER11", again.LoadDisplaySettings().OwnCallsign);
        Assert.Null(again.LoadWarning);
        Assert.Single(Directory.GetFiles(directory, "display.json.corrupt-*"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{ \"OwnCallsign\": \"VIP")]
    public void LoadDisplaySettings_WhenFileIsCorrupt_RestoresLastWorkingCopy(string corrupt)
    {
        var directory = CreateTempDirectory();
        var store = new JsonConfigStore(directory);
        store.SaveDisplaySettings(new TacticalDisplaySettings { OwnCallsign = "VIPER11", MinTrackedAltitudeFt = 200 });
        store.LoadDisplaySettings();
        File.WriteAllText(Path.Combine(directory, "display.json"), corrupt);

        var restored = new JsonConfigStore(directory).LoadDisplaySettings();

        Assert.Equal("VIPER11", restored.OwnCallsign);
        Assert.Equal(200, restored.MinTrackedAltitudeFt);
        Assert.Equal("VIPER11", new JsonConfigStore(directory).LoadDisplaySettings().OwnCallsign);
    }

    [Fact]
    public void LoadDisplaySettings_WhenFileCannotBeRead_PreservesItBeforeSaving()
    {
        var directory = CreateTempDirectory();
        var path = Path.Combine(directory, "display.json");
        new JsonConfigStore(directory).SaveDisplaySettings(new TacticalDisplaySettings { OwnCallsign = "VIPER11" });
        var store = new JsonConfigStore(directory);
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(string.Empty, store.LoadDisplaySettings().OwnCallsign);
            Assert.NotNull(store.LoadWarning);
        }
        Assert.Contains("VIPER11", File.ReadAllText(path));

        store.SaveDisplaySettings(new TacticalDisplaySettings());

        Assert.Contains("VIPER11", File.ReadAllText(Assert.Single(Directory.GetFiles(directory, "display.json.corrupt-*"))));
    }

    [Fact]
    public void LoadDisplaySettings_WaitsForAShortLock()
    {
        var directory = CreateTempDirectory();
        var path = Path.Combine(directory, "display.json");
        new JsonConfigStore(directory).SaveDisplaySettings(new TacticalDisplaySettings { OwnCallsign = "VIPER11" });
        var holder = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        // A dedicated thread, because a busy thread pool could hold the lock for too long.
        var release = new Thread(() =>
        {
            Thread.Sleep(60);
            holder.Dispose();
        });
        release.Start();
        Assert.Equal("VIPER11", new JsonConfigStore(directory).LoadDisplaySettings().OwnCallsign);
        release.Join();
    }

    [Fact]
    public void SaveDisplaySettings_WhenItFails_LeavesNoTemporaryFile()
    {
        var directory = CreateTempDirectory();
        var store = new JsonConfigStore(directory);
        Directory.CreateDirectory(Path.Combine(directory, "display.json", "blocker"));
        Assert.ThrowsAny<Exception>(() => store.SaveDisplaySettings(new TacticalDisplaySettings()));
        Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
    }

    [Fact]
    public void LoadManualTargetMetadata_WhenCorrupt_RestoresLastWorkingCopy()
    {
        var directory = CreateTempDirectory();
        var store = new JsonConfigStore(directory);
        store.SaveManualTargetMetadata(new Dictionary<string, ManualTargetMetadata> { ["42"] = new() });
        Assert.Single(store.LoadManualTargetMetadata());
        File.WriteAllText(Path.Combine(directory, "manual-targets.json"), "{ bad");
        Assert.True(new JsonConfigStore(directory).LoadManualTargetMetadata().ContainsKey("42"));
    }

    [Fact]
    public void SettingsAreCopiedBeforeADowngrade()
    {
        var directory = CreateTempDirectory();
        var store = new JsonConfigStore(directory);
        store.BackUpBeforeDowngrade("0.16.4-rc.3");
        store.SaveDisplaySettings(new TacticalDisplaySettings { OwnCallsign = "VIPER11" });
        store.BackUpBeforeDowngrade("0.16.4-rc.3");
        store.SaveDisplaySettings(new TacticalDisplaySettings());
        Assert.Contains("VIPER11", File.ReadAllText(Path.Combine(directory, "display.json.from-0.16.4-rc.3")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    [InlineData(false)]
    public void BetaVersionChoiceIsStored(bool? choice)
    {
        var store = new JsonConfigStore(CreateTempDirectory());
        store.SaveDisplaySettings(new TacticalDisplaySettings { ReceivePrereleaseUpdates = choice });
        Assert.Equal(choice, store.LoadDisplaySettings().ReceivePrereleaseUpdates);
        Assert.Null(store.LoadWarning);
    }

    private static string CreateTempDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "VTSD-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }
}
