namespace Pushee
{
    // The one file of Pushee.Core that is not copied to the Unity package (sdks/unity/Tools~/sync-core.sh):
    // each package reports its own version as `sdk_version`.
    public sealed partial class PusheeClient
    {
        public const string SdkVersion = "1.1.2";
    }
}
