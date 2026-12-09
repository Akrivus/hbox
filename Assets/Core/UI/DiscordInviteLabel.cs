using System;
using System.IO;
using TMPro;
using UnityEngine;

// Read shared state on the Unity thread: Discord commands can arrive on another thread.
public sealed class DiscordInviteLabel : MonoBehaviour
{
    public TMP_Text Label;
    private DiscordPremiereState state;
    private DateTime nextCheck;

    private void OnEnable() => Refresh();
    private void Update()
    {
        if (DateTime.UtcNow >= nextCheck) Refresh();
    }
    private void Refresh()
    {
        nextCheck = DateTime.UtcNow.AddSeconds(1);
        if (Label == null) return;
        try
        {
            state = state ?? DiscordPremiereState.Open(Path.Combine(Application.persistentDataPath, "hbox-discord-premieres.json"));
            // Preserve the authored link until /invite has first been configured. An explicit clear stays blank.
            if (!state.HasInviteOverride) return;
            var url = state.InviteUrl;
            var text = string.IsNullOrWhiteSpace(url) ? "" : DiscordPremiereState.NormalizeInviteUrl(url).Substring("https://".Length);
            if (Label.text != text) Label.text = text;
        }
        catch (Exception error)
        {
            nextCheck = DateTime.UtcNow.AddSeconds(30);
            Debug.LogWarning("Discord overlay invite could not be read (" + error.GetType().Name + ")");
        }
    }
}
