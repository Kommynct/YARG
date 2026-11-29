// Compile the real runtime integration against Core without requiring Unity for host tests.
namespace YARG.Helpers
{
    public static class PathHelper
    {
        public static string PersistentDataPath { get; set; }
        public static string StreamingAssetsPath { get; set; }
    }
}
