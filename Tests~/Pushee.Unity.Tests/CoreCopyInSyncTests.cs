using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Xunit;

namespace Pushee.Unity.Tests
{
    /// <summary>
    /// Runtime/Core is a verbatim copy of sdks/maui/src/Pushee.Core (a Unity package cannot reference
    /// files outside itself), except SdkVersion.cs: each package reports its own sdk_version. Inside the monorepo this fails when the copy is stale; refresh it with
    /// sdks/unity/Tools~/sync-core.sh. In a mirrored repository without sdks/maui it checks nothing.
    /// </summary>
    public class CoreCopyInSyncTests
    {
        [Fact]
        public void RuntimeCoreEqualsTheMauiCore()
        {
            var unityRoot = Path.GetFullPath(Path.Combine(SourceDirectory(), "..", ".."));
            var copy = Path.Combine(unityRoot, "Runtime", "Core");
            var source = Path.GetFullPath(Path.Combine(unityRoot, "..", "maui", "src", "Pushee.Core"));
            if (!Directory.Exists(source))
            {
                return;
            }

            var expected = CSharpFiles(source);
            var actual = CSharpFiles(copy);

            Assert.Equal(expected, actual);
            foreach (var relative in expected)
            {
                Assert.True(
                    File.ReadAllBytes(Path.Combine(source, relative)).SequenceEqual(File.ReadAllBytes(Path.Combine(copy, relative))),
                    relative + " differs from sdks/maui/src/Pushee.Core; run sdks/unity/Tools~/sync-core.sh");
            }
        }

        private static string[] CSharpFiles(string root)
        {
            if (!Directory.Exists(root))
            {
                return Array.Empty<string>();
            }

            return Directory.GetFiles(root, "*.cs", SearchOption.AllDirectories)
                .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
                .Where(path => !path.StartsWith("obj/", StringComparison.Ordinal) && !path.StartsWith("bin/", StringComparison.Ordinal))
                .Where(path => path != "SdkVersion.cs")
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();
        }

        private static string SourceDirectory([CallerFilePath] string path = "")
        {
            return Path.GetDirectoryName(path)!;
        }
    }
}
