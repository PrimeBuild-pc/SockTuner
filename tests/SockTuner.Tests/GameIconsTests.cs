using System.Globalization;
using System.IO;
using SockTuner.Models;
using SockTuner.Services;
using SockTuner.Views.Controls;

namespace SockTuner.Tests;

public sealed class GameIconsTests
{
    private static GameTitle Game(string id) => GameCatalog.Get(id)!;

    [Theory]
    [InlineData(@"""C:\Games\cs2.exe"",0", @"C:\Games\cs2.exe")]
    [InlineData(@"C:\Steam\steam\games\abc.ico", @"C:\Steam\steam\games\abc.ico")]
    [InlineData(@"C:\Riot\RiotClientServices.exe,0", @"C:\Riot\RiotClientServices.exe")]
    [InlineData(@"C:\Windows\system32\msiexec.dll", null)]
    [InlineData("", null)]
    public void IconFileStripsQuotesAndIndexesAndKeepsOnlyExeOrIco(string value, string? expected) =>
        Assert.Equal(expected, GameIcons.IconFile(value));

    [Fact]
    public void PicksTheGamesOwnExecutableFirst()
    {
        var programs = new[]
        {
            new InstalledProgram("Apex Legends", @"C:\EA\Launcher.exe", null),
            new InstalledProgram("Something", @"""D:\Games\Apex\r5apex.exe"",0", null)
        };
        Assert.Equal(@"D:\Games\Apex\r5apex.exe", GameIcons.Pick(Game("apex-legends"), programs));
    }

    [Fact]
    public void FallsBackToTheProgramNamedLikeTheGame()
    {
        var programs = new[]
        {
            new InstalledProgram("Steam", @"C:\Steam\steam.exe", null),
            new InstalledProgram("Counter-Strike 2", @"C:\Steam\steam\games\8dbc.ico", @"C:\Steam\steamapps\common\Counter-Strike Global Offensive"),
            new InstalledProgram("Call of Duty", @"C:\Battle.net\Call of Duty\cod_launcher.exe", null)
        };
        Assert.Equal(@"C:\Steam\steam\games\8dbc.ico", GameIcons.Pick(Game("cs2"), programs));
        Assert.Equal(@"C:\Battle.net\Call of Duty\cod_launcher.exe", GameIcons.Pick(Game("call-of-duty"), programs));
    }

    [Fact]
    public void NeverPicksALauncherOrAnUnrelatedProgram()
    {
        var programs = new[]
        {
            new InstalledProgram("Riot Vanguard", @"C:\Program Files\Riot Vanguard\vgtray.exe", null),
            new InstalledProgram("Epic Games Launcher", @"C:\Epic\EpicGamesLauncher.exe", null),
            new InstalledProgram("Valorant Tracker", @"C:\Tracker\tracker.exe", null)
        };
        Assert.Null(GameIcons.Pick(Game("valorant"), programs));
        Assert.Null(GameIcons.Pick(Game("fortnite"), programs));
    }

    [Fact]
    public void ReadsAnEpicManifest()
    {
        var file = Path.Combine(Path.GetTempPath(), $"socktuner-{Guid.NewGuid():N}.item");
        try
        {
            File.WriteAllText(file, """{"DisplayName":"Rocket League","InstallLocation":"D:\\Epic\\rocketleague","LaunchExecutable":"Binaries\\Win64\\RocketLeague.exe"}""");
            var program = GameIcons.EpicManifest(file);
            Assert.Equal(new InstalledProgram("Rocket League", @"D:\Epic\rocketleague\Binaries\Win64\RocketLeague.exe", @"D:\Epic\rocketleague"), program);
            Assert.Equal(program!.IconPath, GameIcons.Pick(Game("rocket-league"), [program]));

            File.WriteAllText(file, "{ not json");
            Assert.Null(GameIcons.EpicManifest(file));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void TilesWithoutAnIconShowTheInitial()
    {
        var converter = new GameTileConverter();
        Assert.Equal("C", converter.Convert(Game("call-of-duty"), typeof(string), "initial", CultureInfo.InvariantCulture));
        Assert.Null(converter.Convert(Game("league-of-legends"), typeof(object), "icon", CultureInfo.InvariantCulture));
    }
}
