using System.Collections;
namespace UnityEngine
{
    public class MonoBehaviour
    {
        protected static T FindFirstObjectByType<T>() where T : class => null;
        protected void StartCoroutine(IEnumerator routine) { }
    }
    public class WaitForSecondsRealtime { public WaitForSecondsRealtime(float seconds) { } }
    public static class Application { public static bool isPlaying = true; }
    public static class Debug
    {
        public static void Log(object message) { }
        public static void LogWarning(object message) { }
    }
}
