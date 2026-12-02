// Compile the real runtime integration against Core without requiring Unity for host tests.
namespace YARG.Helpers
{
    public static class PathHelper
    {
        public static string PersistentDataPath { get; set; }
        public static string StreamingAssetsPath { get; set; }
    }
}

namespace YARG.Settings
{
    public static class SettingsManager
    {
        public static TestSettings Settings { get; } = new TestSettings();

        public sealed class TestSettings
        {
            public System.Collections.Generic.List<string> SongFolders { get; } = new System.Collections.Generic.List<string>();
        }
    }
}
