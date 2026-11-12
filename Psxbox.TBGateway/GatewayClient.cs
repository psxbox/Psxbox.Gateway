using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Psxbox.MQTTClient;
using Psxbox.Utils;
using System.Collections.Concurrent;
using System.Text.Json;

namespace Psxbox.TBGateway;

public partial class GatewayClient : IDisposable
{
    public const string GATEWAY_DEVICE_RPC_TOPIC = "v1/gateway/rpc";
    public const string GATEWAY_DEVICE_CONNECT_TOPIC = "v1/gateway/connect";
    public const string GATEWAY_DEVICE_DISCONNECT_TOPIC = "v1/gateway/disconnect";
    public const string GATEWAY_DEVICE_TELEMETRY_TOPIC = "v1/gateway/telemetry";
    public const string GATEWAY_DEVICE_ATTRIBUTES_TOPIC = "v1/gateway/attributes";
    public const string GATEWAY_DEVICE_ATTRIBUTES_REQUEST_TOPIC = "v1/gateway/attributes/request";
    public const string GATEWAY_DEVICE_ATTRIBUTES_RESPONSE_TOPIC = "v1/gateway/attributes/response";
    public const string DEVICE_TELEMETRY_TOPIC = "v1/devices/me/telemetry";
    public const string DEVICE_ATTRIBUTES_TOPIC = "v1/devices/me/attributes";
    public const string DEVICE_RPC_REQUEST_TOPIC = "v1/devices/me/rpc/request/";
    public const string DEVICE_RPC_RESPONSE_TOPIC = "v1/devices/me/rpc/response/";

    public const int ATTRIBUTE_REQUEST_TIMEOUT = 7000;

    private MqttClientInfo _mqttClientInfo;
    private IMqttReconnectClient _mqttClient;
    private readonly ILogger? _logger;
    public event Action<string, byte[]>? OnMessage;

    public bool IsConnected { get; private set; } = false;

    public GatewayInfo GatewayInfo { get; private set; }

    private readonly ConcurrentDictionary<int, TaskCompletionSource<AttributeResponse>> attributeResponses = new();
    private readonly ConcurrentDictionary<string, byte> _connectedDevices = new();
    private readonly SemaphoreSlim _publishThrottle;
    private int _attributeRequestId = 0;
    private bool disposedValue;

    public static GatewayClient GetGatewayClient(IConfiguration configuration, ILogger? logger = null)
    {
        GatewayInfo gateway = new()
        {
            Host = configuration["Gateway:Host"],
            Port = int.Parse(configuration["Gateway:Port"] ?? "0"),
            Token = configuration["Gateway:Token"],
        };

        return new GatewayClient(gateway, logger);
    }

    public GatewayClient(GatewayInfo gateway, ILogger? logger = null)
    {
        GatewayInfo = gateway;
        _logger = logger;
        _publishThrottle = new SemaphoreSlim(gateway.MaxConcurrentPublish, gateway.MaxConcurrentPublish);
        _mqttClientInfo = GetClientInfo();
        _mqttClient = new MqttAutoReconnectClient(_mqttClientInfo, logger);
        _mqttClient.OnMessage += MqttClientOnMessageAsync;
        _mqttClient.OnConnected += MqttClientOnConnectedAsync;
        _mqttClient.OnDisconnected += MqttClientOnDisconnectedAsync;
    }

    internal GatewayClient(GatewayInfo gateway, IMqttReconnectClient mqttClient, ILogger? logger = null)
    {
        GatewayInfo = gateway;
        _logger = logger;
        _publishThrottle = new SemaphoreSlim(gateway.MaxConcurrentPublish, gateway.MaxConcurrentPublish);
        _mqttClientInfo = GetClientInfo();
        _mqttClient = mqttClient;
        _mqttClient.OnMessage += MqttClientOnMessageAsync;
        _mqttClient.OnConnected += MqttClientOnConnectedAsync;
        _mqttClient.OnDisconnected += MqttClientOnDisconnectedAsync;
    }

    internal int AttributeRequestTimeout { get; set; } = ATTRIBUTE_REQUEST_TIMEOUT;

    private Task MqttClientOnDisconnectedAsync()
    {
        // MQTTnet har bir muvaffaqiyatsiz qayta ulanish urinishida ham DisconnectedAsync chaqiradi.
        // Kesh faqat haqiqiy uzilishda tozalanadi, aks holda uzilish davomida har urinishdan keyin
        // har bir qurilma uchun v1/gateway/connect qayta navbatga qo'yiladi.
        // Uzilish paytida navbatga qo'yilgan connect'lar ulanganda telemetriyadan oldin (FIFO) yuboriladi.
        if (IsConnected)
            _connectedDevices.Clear();
        IsConnected = false;
        return Task.CompletedTask;
    }

    private async Task MqttClientOnConnectedAsync()
    {
        IsConnected = true;
        await _mqttClient.SubscribeAsync(GATEWAY_DEVICE_RPC_TOPIC);
        await _mqttClient.SubscribeAsync(GATEWAY_DEVICE_ATTRIBUTES_RESPONSE_TOPIC);
        await _mqttClient.SubscribeAsync(DEVICE_RPC_REQUEST_TOPIC + "+");
    }

    private async Task MqttClientOnMessageAsync(string topic, byte[] msg)
    {
        // This is a gateway self RPC request
        if (topic.StartsWith(DEVICE_RPC_REQUEST_TOPIC))
            await RpcHandlerAsync(topic, msg);

        // Attribute response of the device created by gateway
        else if (topic.StartsWith(GATEWAY_DEVICE_ATTRIBUTES_RESPONSE_TOPIC))
            await AttributesResponseHandlerAsync(msg);

        // Device RPC request
        else if (topic.StartsWith(GATEWAY_DEVICE_RPC_TOPIC))
            await GatewayRpcHandlerAsync(topic, msg);

        OnMessage?.Invoke(topic, msg);
    }

    private MqttClientInfo GetClientInfo()
    {
        return new MqttClientInfo
        {
            UserName = GatewayInfo.Token,
            Password = string.Empty,
            Server = GatewayInfo.Host,
            Port = GatewayInfo.Port,
        };
    }

    public async Task<bool> StartAsync()
    {
        await _mqttClient.StartAsync();
        return _mqttClient.IsConnected;
    }

    public Task SubscribeAsync(string topic) => _mqttClient.SubscribeAsync(topic);

    public Task StopAsync() => _mqttClient.StopAsync();

    public void Update(GatewayInfo gateway)
    {
        GatewayInfo = gateway;
        MqttClientInfo clientInfo = GetClientInfo();
        if (clientInfo.IsEqual(_mqttClientInfo)) return;
        if (_mqttClient.IsConnected)
        {
            StopAsync().Wait(3000);
        }

        _mqttClient.OnMessage -= MqttClientOnMessageAsync;
        _mqttClient.OnConnected -= MqttClientOnConnectedAsync;
        _mqttClient.OnDisconnected -= MqttClientOnDisconnectedAsync;
        _mqttClient.Dispose();

        _mqttClientInfo = clientInfo;
        IsConnected = false;
        _connectedDevices.Clear();
        _mqttClient = new MqttAutoReconnectClient(_mqttClientInfo, _logger);
        _mqttClient.OnMessage += MqttClientOnMessageAsync;
        _mqttClient.OnConnected += MqttClientOnConnectedAsync;
        _mqttClient.OnDisconnected += MqttClientOnDisconnectedAsync;
    }

    public Task UnsubscribeAsync(string topic)
    {
        return _mqttClient.UnsubscribeAsync(topic);
    }

    public Task ConnectDeviceAsync(string deviceId, string deviceType)
    {
        var payload = new
        {
            device = deviceId,
            type = deviceType,
        };

        return SendWithFallbackAsync(GATEWAY_DEVICE_CONNECT_TOPIC, JsonSerializer.Serialize(payload), enqueue: true);
    }

    public async Task ConnectDeviceIfNeededAsync(string deviceId, string deviceType)
    {
        if (_connectedDevices.ContainsKey(deviceId))
            return;

        await ConnectDeviceAsync(deviceId, deviceType);
        _connectedDevices.TryAdd(deviceId, 0);
    }

    public Task DisconnectDeviceAsync(string deviceId)
    {
        var payload = new
        {
            device = deviceId,
        };

        return SendWithFallbackAsync(GATEWAY_DEVICE_DISCONNECT_TOPIC, JsonSerializer.Serialize(payload), enqueue: true);
    }

    public Task SendTelemetryAsync(string payload, bool enqueue = false)
    {
        return SendWithFallbackAsync(GATEWAY_DEVICE_TELEMETRY_TOPIC, payload, enqueue);
    }

    public Task SendTelemetryAsync(string deviceName, List<object> data, bool enqueue = false)
    {
        var payloadDict = new Dictionary<string, List<object>>
        {
            [deviceName] = data
        };
        var payload = JsonSerializer.Serialize(payloadDict);
        return SendTelemetryAsync(payload, enqueue);
    }

    public Task EnqueueAsync(string topic, string? payload = null)
    {
        return _mqttClient.EnqueueMessageAsync(topic, payload ?? "");
    }

    public Task SendAttributesAsync(string payload, bool enqueue = false)
    {
        return SendWithFallbackAsync(GATEWAY_DEVICE_ATTRIBUTES_TOPIC, payload, enqueue);
    }

    public Task SendAttributesAsync(string deviceName, object data, bool enqueue = false)
    {
        var payload = new Dictionary<string, object>
        {
            [deviceName] = data
        };

        var payloadStr = JsonSerializer.Serialize(payload);
        return SendAttributesAsync(payloadStr, enqueue);
    }

    public Task SendAttributeAsync(string deviceName, string attributeKey, object value, bool enqueue = false)
    {
        var payload = new Dictionary<string, object>()
        {
            [$"{attributeKey}"] = value
        };
        return SendAttributesAsync(deviceName, payload, enqueue);
    }

    private async Task SendWithFallbackAsync(string topic, string payload, bool enqueue)
    {
        if (!enqueue)
        {
            await _publishThrottle.WaitAsync().ConfigureAwait(false);
            try
            {
                await _mqttClient.PublishAsync(topic, payload).ConfigureAwait(false);
            }
            finally
            {
                _publishThrottle.Release();
            }
            return;
        }

        // Faqat disconnect holatda enqueue — PendingCount kaskadini oldini olish
        if (!_mqttClient.IsConnected)
        {
            await EnqueueAsync(topic, payload).ConfigureAwait(false);
            return;
        }

        await _publishThrottle.WaitAsync().ConfigureAwait(false);
        try
        {
            await _mqttClient.PublishAsync(topic, payload).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Direct publish failed for topic {topic}, message queued", topic);
            await EnqueueAsync(topic, payload).ConfigureAwait(false);
        }
        finally
        {
            _publishThrottle.Release();
        }
    }

    public Task<bool> WaitForConnect(int timeOut)
    {
        return _mqttClient.WaitForConnectedAsync(TimeSpan.FromMilliseconds(timeOut));
    }

    private async ValueTask<T?> RequestAttributeAsync<T>(string deviceName, string attributeKey,
        bool clientAttribute = true)
    {
        var requestId = GetNextRequestId();

        var tcs = new TaskCompletionSource<AttributeResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        attributeResponses[requestId] = tcs;

        var payload = new
        {
            id = requestId,
            device = deviceName,
            client = clientAttribute,
            key = attributeKey
        };

        try
        {
            await _mqttClient.PublishAsync(GATEWAY_DEVICE_ATTRIBUTES_REQUEST_TOPIC, JsonSerializer.Serialize(payload));
        }
        catch
        {
            attributeResponses.TryRemove(requestId, out _);
            throw;
        }

        return await WaitForAttributeResponse<T>(deviceName, requestId, timeOut: AttributeRequestTimeout);
    }

    public async ValueTask<T?> GetAttribute<T>(string deviceName, string attributeKey, bool client = true)
    {
        try
        {
            return await RequestAttributeAsync<T>(deviceName, attributeKey, client);
        }
        catch (System.Exception ex)
        {
            _logger?.LogError(ex, "Error getting attribute: {ex}", ex.Message);
            return default;
        }
    }

    private async ValueTask<T?> WaitForAttributeResponse<T>(string deviceName, int requestId, int timeOut)
    {
        if (!attributeResponses.TryGetValue(requestId, out var tcs))
        {
            throw new Exception($"No pending attribute request found. RequestId: {requestId}");
        }

        AttributeResponse response;
        try
        {
            response = await tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(timeOut)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            attributeResponses.TryRemove(requestId, out _);
            throw new Exception($"Attribute response timeout. RequestId: {requestId}");
        }

        attributeResponses.TryRemove(requestId, out _);

        if (response.Device != deviceName)
        {
            throw new Exception(
                $"Attribute response device name mismatch. Expected: {deviceName}, Actual: {response.Device}");
        }

        T? value = default;

        if (response.Value.ValueKind != JsonValueKind.Undefined &&
            response.Value.ValueKind != JsonValueKind.Null)
        {
            if (typeof(T) == typeof(string))
            {
                value = Converters.ConvertTo<T>(response.Value.ValueKind == JsonValueKind.String
                    ? response.Value.GetString()
                    : response.Value.GetRawText());
            }
            else
            {
                value = response.Value.Deserialize<T>();
            }
        }

        return value;
    }

    private int GetNextRequestId()
    {
        return Interlocked.Increment(ref _attributeRequestId);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!disposedValue)
        {
            if (disposing)
            {
                OnMessage = null;
                OnDeleteDevice = null;
                OnForceRead = null;
                OnGetDeviceInfo = null;
                OnNewDevice = null;
                OnRenameDevice = null;
                OnSetDeviceInfo = null;
                OnSetEnabled = null;

                foreach (var kvp in attributeResponses)
                    kvp.Value.TrySetCanceled();

                attributeResponses.Clear();
                _mqttClient.Dispose();
            }

            disposedValue = true;
        }
    }

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }
}
