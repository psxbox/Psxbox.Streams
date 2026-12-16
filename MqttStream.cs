using Microsoft.Extensions.Logging;
using MQTTnet;
using Psxbox.MQTTClient;
using Psxbox.Utils;
using System.Buffers;

namespace Psxbox.Streams
{
    public class MqttStream : BaseStream
    {
        private IMqttClient? _mqttClient;
        private MqttAutoReconnectClient? _autoClient;
        private readonly string _subTopic;
        private readonly string _pubTopic;
        private readonly bool _disposeMqttClient;
        private readonly ILogger? _logger;
        private readonly CancellationTokenSource _cts = new();
        private bool _isMqttClientSubscribed = false;
        private bool _isAutoClientSubscribed = false;

        /// <summary>Ulanish (broker'ga ulanish + obuna) uchun chegara.</summary>
        public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);

        /// <summary>Bitta publish uchun chegara.</summary>
        public static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(5);

        /// <summary>Obunani bekor qilish uchun chegara (Close/Dispose).</summary>
        public static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(5);

        public override string Name => "MQTT Stream";

        public override bool IsConnected =>
            _mqttClient?.IsConnected
            ?? _autoClient?.IsConnected
            ?? false;

        public MqttStream(IMqttClient mqttClient, string subTopic, string pubTopic,
            int timeOut = 7000, bool disposeMqttClient = false, ILogger? logger = null, bool use7E1 = false)
                : base(timeOut, use7E1)
        {
            this._mqttClient = mqttClient;
            this._subTopic = subTopic;
            this._pubTopic = pubTopic;
            this._disposeMqttClient = disposeMqttClient;
            this._logger = logger;
        }

        // New constructor for auto reconnect client (MQTTnet v5)
        public MqttStream(MqttAutoReconnectClient autoClient, string subTopic, string pubTopic, int timeOut = 7000,
            bool disposeMqttClient = false, ILogger? logger = null, bool use7E1 = false) : base(timeOut, use7E1)
        {
            this._autoClient = autoClient;
            this._subTopic = subTopic;
            this._pubTopic = pubTopic;
            this._disposeMqttClient = disposeMqttClient;
            this._logger = logger;
        }

        private Task MangedClientOnMessage(string topic, byte[] payload)
        {
            if (topic != _subTopic) return Task.CompletedTask;

            LogReceivedMessage(topic, payload);

            if (payload != null && payload.Length > 0)
                _channel.Writer.TryWrite(payload);

            return Task.CompletedTask;
        }

        private Task AutoClientOnMessage(string topic, byte[] payload)
        {
            if (topic != _subTopic) return Task.CompletedTask;

            LogReceivedMessage(topic, payload);

            if (payload != null && payload.Length > 0)
                _channel.Writer.TryWrite(payload);

            return Task.CompletedTask;
        }

        // MqttAutoReconnectClient/IMqttClient CleanStart(true) bilan ulanadi, shuning uchun
        // broker har bir qayta ulanishda (masalan tarmoq uzilishidan keyingi fon rejimidagi
        // avtomatik reconnect) oldingi obunani unutadi. Bu handlerlar har safar ulanish
        // (qayta) tiklanganda obunani qaytadan o'rnatadi — aks holda stream "ulangan" bo'lib
        // ko'rinadi-yu, hech qanday xabar hech qachon kelmay qoladi.
        private async Task AutoClient_ConnectedAsync()
        {
            if (_autoClient is null) return;

            try
            {
                await _autoClient.SubscribeAsync(_subTopic).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Qayta ulanishdan keyin {Topic} ga qayta obuna bo'lishda xato", _subTopic);
            }
        }

        private async Task MqttClient_ConnectedAsync(MqttClientConnectedEventArgs arg)
        {
            if (_mqttClient is null) return;

            try
            {
                await _mqttClient.SubscribeAsync(_subTopic).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Qayta ulanishdan keyin {Topic} ga qayta obuna bo'lishda xato", _subTopic);
            }
        }

        private Task MqttClient_ApplicationMessageReceivedAsync(MqttApplicationMessageReceivedEventArgs arg)
        {
            var topic = arg.ApplicationMessage.Topic;
            var payload = arg.ApplicationMessage.Payload.ToArray();

            if (payload is null) return Task.CompletedTask;

            if (topic != _subTopic) return Task.CompletedTask;

            LogReceivedMessage(topic, payload);

            if (payload.Length > 0)
                _channel.Writer.TryWrite(payload);

            return Task.CompletedTask;
        }

        private void LogReceivedMessage(string topic, byte[] payload)
        {
            if (_logger?.IsEnabled(LogLevel.Debug) == true)
            {
                _logger.LogDebug("Received message on topic {Topic}, Payload: {Payload}",
                    topic, Convert.ToHexString(payload));
            }
        }

        // Sinxron metodlar faqat moslik uchun: timeout va xatolar async metod ichida
        // tekshiriladi va shu yerdan tashqariga chiqadi (avval .Wait(TimeSpan) natijasi
        // tashlab yuborilardi va timeout'da hech qanday xato chiqmasdi).
        public override void Write(byte[] data) => WriteAsync(data).GetAwaiter().GetResult();

        public override async Task WriteAsync(byte[] data)
        {
            ArgumentNullException.ThrowIfNull(data);

            var mqttClient = _mqttClient;
            var autoClient = _autoClient;
            if (mqttClient is null && autoClient is null)
                throw new ObjectDisposedException(GetType().Name);

            if (_logger?.IsEnabled(LogLevel.Debug) == true)
            {
                _logger.LogDebug("Publishing to topic {Topic}, Payload: {Payload}",
                    _pubTopic, Convert.ToHexString(data));
            }

            // Chaqiruvchining massivini o'zgartirmaymiz: qayta urinishda xuddi shu massiv
            // yuborilsa, 7E1 ikki marta qo'llanib juftlik biti teskari bo'lib qolardi.
            var payload = Use7E1 ? data.ConvertTo7Bit('E') : data;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            timeoutCts.CancelAfter(WriteTimeout);

            try
            {
                if (mqttClient != null)
                {
                    var msg = new MqttApplicationMessageBuilder()
                        .WithTopic(_pubTopic)
                        .WithPayload(payload)
                        .Build();

                    await mqttClient.PublishAsync(msg, timeoutCts.Token).ConfigureAwait(false);
                }

                if (autoClient != null)
                {
                    await autoClient.PublishAsync(_pubTopic, payload, timeoutCts.Token).ConfigureAwait(false);
                }
            }
            // MQTTnet bekor qilishni ba'zan MqttCommunicationException ("Connection closed")
            // ko'rinishida beradi, shuning uchun xato turiga emas, token holatiga qaraymiz.
            catch (Exception ex) when (timeoutCts.IsCancellationRequested && !_cts.IsCancellationRequested)
            {
                _logger?.LogError(ex, "Write timeout ({Seconds} s) on topic {Topic}", WriteTimeout.TotalSeconds, _pubTopic);
                throw new TimeoutException($"MQTT write timeout ({WriteTimeout.TotalSeconds:0} s), topic: {_pubTopic}", ex);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.LogError(ex, "Write error: {Message}", ex.Message);
                throw;
            }
        }

        public override void Connect() => ConnectAsync().GetAwaiter().GetResult();

        private readonly SemaphoreSlim connectSemaphore = new(1, 1);

        public override Task ConnectAsync() => ConnectAsync(CancellationToken.None);

        /// <summary>
        /// Broker'ga ulanadi va <c>subTopic</c>ga obuna bo'ladi. Muvaffaqiyatsiz bo'lsa xato
        /// tashlaydi: <see cref="ConnectTimeout"/> o'tsa <see cref="TimeoutException"/>,
        /// <paramref name="cancellationToken"/> bekor qilinsa <see cref="OperationCanceledException"/>.
        /// </summary>
        public override async Task ConnectAsync(CancellationToken cancellationToken)
        {
            await connectSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                var mqttClient = _mqttClient;
                var autoClient = _autoClient;
                if (mqttClient is null && autoClient is null)
                    throw new ObjectDisposedException(GetType().Name);

                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, cancellationToken);
                linkedCts.CancelAfter(ConnectTimeout);

                try
                {
                    if (mqttClient != null)
                    {
                        if (!mqttClient.IsConnected)
                            await mqttClient.ConnectAsync(mqttClient.Options, linkedCts.Token).ConfigureAwait(false);

                        if (!_isMqttClientSubscribed)
                        {
                            await mqttClient.SubscribeAsync(_subTopic, cancellationToken: linkedCts.Token).ConfigureAwait(false);
                            mqttClient.ApplicationMessageReceivedAsync += MqttClient_ApplicationMessageReceivedAsync;
                            mqttClient.ConnectedAsync += MqttClient_ConnectedAsync;
                            _isMqttClientSubscribed = true;
                        }
                    }

                    if (autoClient != null)
                    {
                        if (!autoClient.IsConnected)
                            await autoClient.StartAsync(linkedCts.Token).ConfigureAwait(false);

                        if (!_isAutoClientSubscribed)
                        {
                            await autoClient.SubscribeAsync(_subTopic, linkedCts.Token).ConfigureAwait(false);
                            autoClient.OnMessage += AutoClientOnMessage;
                            autoClient.OnConnected += AutoClient_ConnectedAsync;
                            _isAutoClientSubscribed = true;
                        }
                    }
                }
                // MQTTnet bekor qilishni ba'zan MqttConnectingFailedException ("Connection closed")
                // ko'rinishida beradi, shuning uchun xato turiga emas, token holatiga qaraymiz.
                catch (Exception ex) when (linkedCts.IsCancellationRequested)
                {
                    if (cancellationToken.IsCancellationRequested || _cts.IsCancellationRequested)
                    {
                        if (ex is OperationCanceledException) throw;
                        throw new OperationCanceledException("MQTT ulanish bekor qilindi", ex,
                            cancellationToken.IsCancellationRequested ? cancellationToken : _cts.Token);
                    }

                    _logger?.LogError(ex, "Connect timeout ({Seconds} s), topic {Topic}", ConnectTimeout.TotalSeconds, _subTopic);
                    throw new TimeoutException($"MQTT connect timeout ({ConnectTimeout.TotalSeconds:0} s), topic: {_subTopic}", ex);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger?.LogError(ex, "Connect error: {Message}", ex.Message);
                    throw;
                }
            }
            finally
            {
                connectSemaphore.Release();
            }
        }

        public override void Close() => CloseAsync().GetAwaiter().GetResult();

        public override async Task CloseAsync()
        {
            await connectSemaphore.WaitAsync().ConfigureAwait(false);

            // Close/Dispose tozalash bosqichi: xatolar log'ga yoziladi va yutiladi (obuna
            // allaqachon yo'qolgan bo'lishi mumkin), lekin kutish vaqti cheklangan.
            using var timeoutCts = new CancellationTokenSource(CloseTimeout);

            try
            {
                if (_mqttClient is not null && _isMqttClientSubscribed)
                {
                    _mqttClient.ApplicationMessageReceivedAsync -= MqttClient_ApplicationMessageReceivedAsync;
                    _mqttClient.ConnectedAsync -= MqttClient_ConnectedAsync;
                    if (_mqttClient.IsConnected) await _mqttClient.UnsubscribeAsync(_subTopic, timeoutCts.Token).ConfigureAwait(false);
                    _isMqttClientSubscribed = false;
                }

                if (_autoClient is not null && _isAutoClientSubscribed)
                {
                    _autoClient.OnMessage -= AutoClientOnMessage;
                    _autoClient.OnConnected -= AutoClient_ConnectedAsync;
                    if (_autoClient.IsConnected) await _autoClient.UnsubscribeAsync(_subTopic, timeoutCts.Token).ConfigureAwait(false);
                    _isAutoClientSubscribed = false;
                }
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Close error for topic {Topic}: {Message}", _subTopic, ex.Message);
            }
            finally
            {
                connectSemaphore.Release();
            }
        }

        public override async ValueTask DisposeAsync()
        {
            try
            {
                await CloseAsync().ConfigureAwait(false);
                await _cts.CancelAsync().ConfigureAwait(false);

                if (_disposeMqttClient)
                {
                    if (_mqttClient is not null && _mqttClient.IsConnected)
                        await _mqttClient.DisconnectAsync().ConfigureAwait(false);

                    if (_autoClient is not null)
                    {
                        await _autoClient.StopAsync(_cts.Token).ConfigureAwait(false);
                    }

                    _mqttClient?.Dispose();
                    _autoClient?.Dispose();
                }
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Dispose error: {Message}", ex.Message);
            }
            finally
            {
                _mqttClient = null;
                _autoClient = null;

                await base.DisposeAsync().ConfigureAwait(false);
                GC.SuppressFinalize(this);
            }
        }
    }
}