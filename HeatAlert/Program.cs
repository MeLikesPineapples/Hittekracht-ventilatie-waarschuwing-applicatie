using System.Net.Http;
using System.Text.Json.Serialization;
using System.Text.Json;
using System.Runtime.CompilerServices;
using System.Buffers.Text;
using System.Globalization;
using MQTTnet;
using MQTTnet.Client;
using Microsoft.Extensions.Configuration;

namespace HeatAlert
{
    internal class Program {
        static async Task Main(string[] args) {
            WbgtApiClient apiClient = new WbgtApiClient();
            WbgtCsvParser csvParser = new WbgtCsvParser();
            WbgtMqttListener listener = new WbgtMqttListener(apiClient, csvParser);

            await listener.StartListeningAsync();
        }
    }

    public class WbgtApiClient {

        private HttpClient client;
        private string baseUrl;
        private string apiKey;

        public WbgtApiClient()
        {
            client = new HttpClient();
            baseUrl = "https://api.dataplatform.knmi.nl/open-data/v1/datasets/wet_bulb_globe_temperature/versions/3.0/files";
            apiKey = "eyJvcmciOiI1ZTU1NGUxOTI3NGE5NjAwMDEyYTNlYjEiLCJpZCI6ImVlNDFjMWI0MjlkODQ2MThiNWI4ZDViZDAyMTM2YTM3IiwiaCI6Im11cm11cjEyOCJ9";
            client.DefaultRequestHeaders.Add("Authorization", apiKey);
        }

        public async Task<string> GetDownloadUrlFromApiUrlAsync(string apiUrl) {
            try {
                // doe een GET request
                HttpResponseMessage response = await this.client.GetAsync(apiUrl);
                string content = await response.Content.ReadAsStringAsync();

                string downloadUrl = JsonSerializer.Deserialize<WbgtDownloadUrlResponse>(content).temporaryDownloadUrl ?? "downloadUrl not found";

                // return de download URL uit de response
                return downloadUrl;
            } catch (HttpRequestException ex) {
                Console.WriteLine($"Netwerkfout: {ex.Message}");
                throw; // gooi de exception door zodat Main hem kan afvangen
            } catch (Exception ex) {
                Console.WriteLine($"Fout bij ophalen downloadlink: {ex.Message}");
                throw;
            }
        }

        public async Task<string> DownloadCsvAsync(string downloadUrl)
        {
            HttpClient s3Client = new HttpClient();

            try {
                HttpResponseMessage response = await s3Client.GetAsync(downloadUrl);
                string csvContent = await response.Content.ReadAsStringAsync();
                return csvContent;
            }
            catch (HttpRequestException ex)
            {
                Console.WriteLine($"Netwerkfout: {ex.Message}");
                throw; // gooi de exception door zodat Main hem kan afvangen
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Fout bij ophalen csv: {ex.Message}");
                throw;
            }

        }
    }

    public class WbgtCsvParser {
        public List<WbgtMeasurement> ParseCsv(string csvContent)
        {
            List<WbgtMeasurement> measurements = new List<WbgtMeasurement>();

            string[] lines = csvContent.Split('\n');

            foreach (string line in lines)
            {
                // sla lege regels en comment/header regels over
                if (line.StartsWith("#") || line.StartsWith("station") || line.Trim() == "")
                    continue;

                string[] parts = line.Split(',');

                WbgtMeasurement measurement = new WbgtMeasurement
                {
                    Station = parts[0],
                    Lat = double.Parse(parts[1]),
                    Lon = double.Parse(parts[2]),
                    Wbgt = double.Parse(parts[3]),
                    HeatForce = parts[4].Trim() == "" ? null : int.Parse(parts[4].Trim())
                };

                measurements.Add(measurement);
            }

            return measurements;
        }
    }

    public record WbgtFile {
        public string filename { get; init; }
        public int size { get; init; }
        public string created { get; init; }

        [JsonPropertyName("lastModified")]
        public string LastModified { get; init; }
    }

    public record WbgtResponse {
        public bool isTruncated { get; init; }
        public int resultCount { get; init; }
        public List<WbgtFile>? files { get; init; }
        public int maxResults { get; init; }
        public string startAfterFilename { get; init; }
        public string nextPageToken { get; init; }
    }

    public record WbgtDownloadUrlResponse {
        public string contentType { get; init; }
        public string size { get; init; }

        [JsonPropertyName("lastModified")]
        public string LastModified { get; init; }
        public string temporaryDownloadUrl { get; init; }
    }

    public record WbgtMeasurement
    {
        public string? Station { get; init; }
        public double Lat { get; init; }
        public double Lon { get; init; }
        public double Wbgt { get; init; }
        public int? HeatForce { get; init; }  // nullable want buitenlandse stations hebben geen waarde
    }

    public class WbgtMqttListener
    {
        private readonly WbgtApiClient _apiClient;
        private readonly WbgtCsvParser _csvParser;

        private string apiKey;

        public WbgtMqttListener(WbgtApiClient apiClient, WbgtCsvParser csvParser) {

            _apiClient = apiClient;
            _csvParser = csvParser;

            var config = new ConfigurationBuilder()
                .AddJsonFile("appsettings.local.json", optional: true)
                .Build();

            apiKey = config["Knmi:ApiKey"] ?? throw new Exception("API key niet gevonden");
        }

        public async Task StartListeningAsync()
        {
            var mqttFactory = new MqttFactory();
            var mqttClient = mqttFactory.CreateMqttClient();

            var options = new MqttClientOptionsBuilder()
                .WithWebSocketServer(o => o.WithUri("wss://mqtt.dataplatform.knmi.nl:443/mqtt"))
                .WithProtocolVersion(MQTTnet.Formatter.MqttProtocolVersion.V500)
                .WithCredentials("", this.apiKey)
                .WithClientId(Guid.NewGuid().ToString())
                .WithSessionExpiryInterval(24 * 60 * 60)
                .WithCleanSession(false)
                .WithTlsOptions(o => o.UseTls())
                .Build();

            mqttClient.ApplicationMessageReceivedAsync += OnMessageReceived;

            await mqttClient.ConnectAsync(options);

            await mqttClient.SubscribeAsync("dataplatform/file/v1/wet_bulb_globe_temperature/3.0/created");

            Console.WriteLine("Luisteren naar KNMI updates...");

            Console.ReadLine();
        }

        private async Task OnMessageReceived(MqttApplicationMessageReceivedEventArgs e)
        {
            try
            {
                string payload = e.ApplicationMessage.ConvertPayloadToString();

                MqttMessage? message = JsonSerializer.Deserialize<MqttMessage>(payload);
                MqttMessageData data = message?.data ?? throw new Exception("Geen data in MQTT bericht");

                string downloadUrl = await _apiClient.GetDownloadUrlFromApiUrlAsync(data.url!);
                string csvContent = await _apiClient.DownloadCsvAsync(downloadUrl);
                List<WbgtMeasurement> measurements = _csvParser.ParseCsv(csvContent);

                Console.WriteLine($"\n=== Nieuwe meting: {data.filename} ===");
                foreach (WbgtMeasurement m in measurements)
                {
                    Console.WriteLine($"Station {m.Station}: WBGT={m.Wbgt:F1}°C, Hittekracht={m.HeatForce}");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Fout bij verwerken bericht: {ex.Message}");
            }
        }
    }

    public record MqttMessageData
    {
        public string? filename { get; init; }
        public string? url { get; init; }
    }

    public record MqttMessage
    {
        public MqttMessageData? data { get; init; }
    }
}