#:package SixLabors.ImageSharp@3.2.1
#:package DotnetPackaging.Deb@11.0.12
#:package DotnetPackaging.Rpm@11.0.12
#:property PublishAot=false

using System.IO.Abstractions;
using DotnetPackaging;
using DotnetPackaging.Deb;
using DotnetPackaging.Rpm;
using Zafiro.DivineBytes;
using Zafiro.DivineBytes.System.IO;

// Package the tested files without asking the packager to publish the project again.
if (args is not [var input, var prefix, var version])
    throw new ArgumentException("Expected a staging directory, output prefix and version.");

var files = new DirectoryContainer(new DirectoryInfoWrapper(new FileSystem(), new DirectoryInfo(input))).AsRoot();
var metadata = new FromDirectoryOptions()
    .WithName("reflex-proxy")
    .WithExecutableName("reflex-proxy")
    .WithVersion(version)
    .WithMaintainer("Scott Galloway <scott@mostlylucid.net>")
    .WithVendor("Scott Galloway")
    .WithHomepage(new Uri("https://github.com/scottgal/reflex"))
    .WithSection("net")
    .WithLicense("AGPL-3.0-only")
    .WithSummary("Experimental behavioural reverse proxy");
metadata.WithIsTerminal(true);

foreach (var format in new[] { "deb", "rpm" })
{
    var package = format == "deb"
        ? await new DebPackager().Pack(files, metadata)
        : await new RpmPackager().Pack(files, metadata);
    if (package.IsFailure) throw new InvalidOperationException(package.Error);
    var saved = await package.Value.WriteTo($"{prefix}.{format}");
    if (saved.IsFailure) throw new IOException(saved.Error);
}
