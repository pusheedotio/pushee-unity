#if UNITY_IOS
using System.IO;
using UnityEditor;
using UnityEditor.Callbacks;
using UnityEditor.iOS.Xcode;

namespace Pushee.Editor
{
    /// <summary>
    /// Adds the Push Notifications capability (the <c>aps-environment</c> entitlement) and the
    /// <c>remote-notification</c> background mode (silent pushes) to the generated Xcode project. Development builds get <c>development</c> (the APNs sandbox), release
    /// builds <c>production</c>; the plugin reports the environment of the provisioning profile it is
    /// signed with (contract rule 9). Turn it off with the scripting define <c>PUSHEE_NO_IOS_POSTPROCESS</c>
    /// if you manage entitlements yourself.
    /// </summary>
    public static class PusheeIosBuildPostprocessor
    {
        [PostProcessBuild(100)]
        public static void OnPostprocessBuild(BuildTarget target, string pathToBuiltProject)
        {
#if !PUSHEE_NO_IOS_POSTPROCESS
            if (target != BuildTarget.iOS)
            {
                return;
            }

            var projectPath = PBXProject.GetPBXProjectPath(pathToBuiltProject);
            var project = new PBXProject();
            project.ReadFromFile(projectPath);
            var targetGuid = project.GetUnityMainTargetGuid();
            var entitlements = project.GetBuildPropertyForAnyConfig(targetGuid, "CODE_SIGN_ENTITLEMENTS");
            if (string.IsNullOrEmpty(entitlements))
            {
                entitlements = "Unity-iPhone/Unity-iPhone.entitlements";
            }

            var manager = new ProjectCapabilityManager(projectPath, entitlements, null, targetGuid);
            manager.AddPushNotifications(EditorUserBuildSettings.development);
            // Silent (background) pushes reach the app only with the remote-notification background mode.
            manager.AddBackgroundModes(BackgroundModesOptions.RemoteNotifications);
            manager.WriteToFile();

            // The plugin uses UserNotifications and Security (also declared in the plugin's import settings).
            var frameworkGuid = project.GetUnityFrameworkTargetGuid();
            project.ReadFromFile(projectPath);
            project.AddFrameworkToProject(frameworkGuid, "UserNotifications.framework", false);
            project.AddFrameworkToProject(frameworkGuid, "Security.framework", false);
            File.WriteAllText(projectPath, project.WriteToString());
#endif
        }
    }
}
#endif
