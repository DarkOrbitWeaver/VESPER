using System.Text.Json.Serialization;

namespace Vesper.Setup;

// Keep the existing journal/manifest wire format. These records are also
// consumed by interrupted installs created by older releases.
[JsonSerializable(typeof(InstallJournal))]
[JsonSerializable(typeof(PayloadManifest))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(byte[]))]
internal partial class SetupJsonContext : JsonSerializerContext { }
