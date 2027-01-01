using SharpPyxis.SqlServer.Facets.Mcp;

namespace SharpPyxis.SqlServer.Facets.Tests;

/// <summary>What the executable accepts on its command line, and the file the server and configure share.</summary>
public sealed class CommandLineTests
{
    private static readonly string File = Path.Combine(Path.GetTempPath(), "my connections.dat");

    [Fact]
    public void No_argument_keeps_every_default()
    {
        var line = CommandLine.Parse([]);

        Assert.Null(line.Verb);
        Assert.Null(line.ConfigPath);
    }

    [Fact]
    public void The_file_of_connections_is_taken_wherever_it_is_given()
    {
        string[][] forms =
        [
            ["--config", File], [$"--config={File}"], ["serve", "--config", File], ["--config", File, "serve"],
            ["configure", "add", "--config", File], ["configure", "--config", File, "add"], ["--CONFIG", File],
        ];

        Assert.All(forms, form => Assert.Equal(File, CommandLine.Parse(form).ConfigPath));
    }

    // configure and server_info show this path: relative, it would name another file from another folder.
    [Fact]
    public void A_relative_file_becomes_a_full_path()
    {
        Assert.Equal(Path.GetFullPath("client.dat"), CommandLine.Parse(["--config", "client.dat"]).ConfigPath);
    }

    [Theory]
    [InlineData("set-password")]
    [InlineData("set-export-root")]
    public void Configure_keeps_its_sub_command_and_its_identifier(string action)
    {
        var line = CommandLine.Parse(["configure", action, "--config", File, "2"]);

        Assert.Equal("configure", line.Verb);
        Assert.Equal([action, "2"], line.Arguments);
    }

    // Ignored, each of these would start the server, or write a connection, against the default file.
    [Theory]
    [InlineData("--confg", "--confg", "client.dat")]
    [InlineData("--confg", "serve", "--confg", "client.dat")]
    [InlineData("--confg", "configure", "add", "--confg", "client.dat")]
    [InlineData("Files\\client.dat", "serve", "--config", "C:\\My", "Files\\client.dat")]
    [InlineData("Files\\client.dat", "configure", "list", "--config", "C:\\My", "Files\\client.dat")]
    [InlineData("server", "server")]
    [InlineData("extra", "configure", "remove", "2", "extra")]
    public void An_unknown_argument_is_refused_by_name(string refused, params string[] args)
    {
        var exception = Assert.Throws<InvalidOperationException>(() => CommandLine.Parse(args));

        Assert.StartsWith($"Unexpected argument '{refused}'.", exception.Message);
    }

    [Theory]
    [InlineData("--config")]
    [InlineData("--config=")]
    [InlineData("--config", "")]
    public void An_option_without_its_value_is_refused(params string[] args)
    {
        var exception = Assert.Throws<InvalidOperationException>(() => CommandLine.Parse(args));

        Assert.Equal("--config needs a value.", exception.Message);
    }

    [Fact]
    public void An_option_given_twice_is_refused()
    {
        var exception = Assert.Throws<InvalidOperationException>(
            () => CommandLine.Parse(["--config", "a.dat", "--config", "b.dat"]));

        Assert.Equal("--config is given twice.", exception.Message);
    }

    [Fact]
    public void The_command_line_comes_before_the_environment()
    {
        Assert.Equal(File, FacetsSettings.FromEnvironment(File).ConfigPath);
    }

    // The console where it is typed does not have the environment of the server.
    [Fact]
    public void A_command_names_its_file_unless_it_is_the_default_one()
    {
        Assert.Equal("configure add", Configurator.Command("add", ConnectionStore.DefaultPath));
        Assert.Equal($"configure add --config \"{File}\"", Configurator.Command("add", File));
    }
}
