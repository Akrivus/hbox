using System.Collections;
using System.IO;
using System.Threading;
using UnityEngine;

public class VaultManager : MonoBehaviour
{
    public static VaultManager Instance => _instance ??= FindFirstObjectByType<VaultManager>();
    private static VaultManager _instance;
    private readonly CancellationTokenSource shutdown = new CancellationTokenSource();

    private void Awake()
    {
        StartCoroutine(GitPullVaultCoroutine());
    }

    private IEnumerator GitPullVaultCoroutine()
    {
        do
        {
            yield return new WaitForSecondsRealtime(300f);
            Debug.Log("Vault sync started (fetch origin main, then hard reset).");
            var pull = VaultGitPull.RunAsync(Path.GetFullPath("./Vault"), shutdown.Token);
            while (!pull.IsCompleted)
                yield return null;
            if (pull.IsFaulted)
                Debug.LogWarning($"Vault sync failed: {pull.Exception.GetBaseException().Message}");
            else if (!pull.IsCanceled)
                Debug.Log($"Vault sync completed: {pull.Result.Trim()}");
        } while (Application.isPlaying);
    }

    private void OnDestroy()
    {
        shutdown.Cancel();
        if (_instance == this) _instance = null;
    }
}
