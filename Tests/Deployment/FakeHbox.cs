using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;

// An isolated stand-in for the Unity player, with the same file handshake.
class FakeHbox
{
    static void Main()
    {
        using var config = JsonDocument.Parse(File.ReadAllText("hbox.json"));
        var port = config.RootElement[0].GetProperty("Port").GetInt32();
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        var started = DateTime.UtcNow;
        var generationUntil = DateTime.MinValue;
        while (true)
        {
            if (File.Exists(".hbox-deploy-request.json"))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(".hbox-deploy-request.json"));
                    // Simulate existing work for a short interval before allowing quit.
                    var ready = !File.Exists("HBOX_Data/never-ready") && (DateTime.UtcNow - started).TotalSeconds > 2 && DateTime.UtcNow >= generationUntil;
                    File.WriteAllText(".hbox-deploy-status.json", JsonSerializer.Serialize(new { token = doc.RootElement.GetProperty("token").GetString(), ready, active = ready ? 0 : 1 }));
                    if (ready && doc.RootElement.GetProperty("quit").GetBoolean()) return;
                }
                catch (IOException) { }
                catch (JsonException) { }
            }
            if (listener.Pending())
            {
                using var client = listener.AcceptTcpClient();
                using var stream = client.GetStream();
                stream.ReadTimeout = 2000;
                var buffer = new byte[4096];
                var count = stream.Read(buffer, 0, buffer.Length);
                var request = Encoding.ASCII.GetString(buffer, 0, count);
                var body = File.Exists("HBOX_Data/bad-health") ? "{\"status\":\"starting\",\"listening\":false}" : "{\"status\":\"ok\",\"listening\":true}";
                if (request.StartsWith("GET /api/channels ") && File.Exists("HBOX_Data/legacy-status"))
                    body = "[{\"isGenerating\":false},{\"isGenerating\":false}]";
                if (File.Exists("HBOX_Data/allow-test-generation"))
                {
                    if (request.StartsWith("POST /api/channels/polbots-default/ideas "))
                    {
                        generationUntil = DateTime.UtcNow.AddSeconds(4);
                        body = "{}";
                    }
                    if (request.StartsWith("GET /api/channels "))
                        body = JsonSerializer.Serialize(new[] { new { slug = "polbots-default", active = true, isGenerating = DateTime.UtcNow < generationUntil } });
                }
                var response = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}");
                stream.Write(response);
            }
            Thread.Sleep(30);
        }
    }
}
