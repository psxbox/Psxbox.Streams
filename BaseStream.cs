using Psxbox.Utils;
using System.Text;
using System.Threading.Channels;

namespace Psxbox.Streams
{
    /// <summary>
    /// Kelgan ma'lumot bo'laklari <see cref="_channel"/> ga yoziladi, o'qish metodlari ularni
    /// iste'mol qiladi. Bufer (joriy bo'lak) bo'yicha o'qish sinxron "tez yo'l"da bajariladi —
    /// <see cref="CancellationTokenSource"/>/timer faqat channel'dan yangi bo'lak kutish kerak
    /// bo'lganda yaratiladi va bitta operatsiya uchun bitta bo'ladi.
    /// </summary>
    public abstract class BaseStream(int operationTimeout, bool use7E1 = false) : IStream
    {
        public int OperationTimeout { get => OperationTimeoutMs; set => OperationTimeoutMs = value; }

        protected readonly Channel<byte[]> _channel = Channel.CreateUnbounded<byte[]>();

        protected int OperationTimeoutMs = operationTimeout;
        protected bool Use7E1 = use7E1;

        private byte[]? _currentChunk;
        private int _currentChunkOffset;

        /// <summary>
        /// Ulanish uzilganini bildiruvchi belgi: channel'ga ma'lumotdan keyin yoziladi, shuning uchun
        /// uzilishdan oldin kelgan baytlar avval o'qiladi, keyin kutayotgan o'qish darhol xato beradi.
        /// </summary>
        private static readonly byte[] ConnectionLostMarker = new byte[1];
        private volatile Exception? _connectionLost;

        public abstract string Name { get; }
        public abstract bool IsConnected { get; }
        public bool Available => _currentChunk != null && _currentChunkOffset < _currentChunk.Length
            || _channel.Reader.TryPeek(out var next) && !ReferenceEquals(next, ConnectionLostMarker);

        public virtual void Flush()
        {
            while (_channel.Reader.TryRead(out _)) { }
            _currentChunk = null;
            _currentChunkOffset = 0;
        }

        /// <summary>
        /// Ulanish uzildi (masalan, masofaviy tomon yopdi): kutayotgan va keyingi o'qishlar timeout'ni
        /// kutmasdan <paramref name="error"/> bilan tugaydi. Qayta ulanganda <see cref="ClearConnectionLost"/>.
        /// </summary>
        protected void SignalConnectionLost(Exception error)
        {
            _connectionLost = error;
            _channel.Writer.TryWrite(ConnectionLostMarker);
        }

        /// <summary>Yangi ulanish ochilganda uzilish belgisini va eski ma'lumotni tozalaydi.</summary>
        protected void ClearConnectionLost()
        {
            _connectionLost = null;
            Flush();
        }

        private bool IsConnectionLostNext()
            => _channel.Reader.TryPeek(out var next) && ReferenceEquals(next, ConnectionLostMarker);

        private Exception ConnectionLostError()
            => _connectionLost ?? new IOException("Ulanish uzildi.");

        // ====================== SINXRON READ ======================
        public virtual int Read(byte[] data)
        {
            ArgumentNullException.ThrowIfNull(data);
            return ReadAsync(data, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        }

        public virtual byte Read()
            => ReadAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();

        // ====================== ICHKI: BUFERDAN ======================

        /// <summary>Buferdan (joriy bo'lak yoki channel'da tayyor turgan bo'lak) bitta bayt — kutmasdan.</summary>
        private bool TryReadBufferedByte(out byte value)
        {
            while (true)
            {
                // Flush() bilan poyga bo'lmasligi uchun maydon bir marta o'qiladi
                var current = _currentChunk;
                if (current != null && _currentChunkOffset < current.Length)
                {
                    value = current[_currentChunkOffset++];
                    if (_currentChunkOffset >= current.Length)
                    {
                        _currentChunk = null;
                        _currentChunkOffset = 0;
                    }
                    return true;
                }

                // Uzilish belgisi bu yerda iste'mol qilinmaydi: xato asinxron yo'lda (WaitNextChunkAsync)
                // beriladi, ValueTask qaytaruvchi metod sinxron exception tashlamasin
                if (IsConnectionLostNext() || !_channel.Reader.TryRead(out var chunk))
                {
                    value = 0;
                    return false;
                }

                if (chunk.Length == 0)
                    throw new TimeoutException("Empty chunk received");

                _currentChunk = chunk;
                _currentChunkOffset = 0;
            }
        }

        /// <summary>Buferdan <paramref name="destination"/> ga iloji boricha ko'p bayt — kutmasdan.</summary>
        private int CopyBuffered(Span<byte> destination)
        {
            int copied = 0;
            while (copied < destination.Length)
            {
                var current = _currentChunk;
                if (current != null && _currentChunkOffset < current.Length)
                {
                    var toCopy = Math.Min(current.Length - _currentChunkOffset, destination.Length - copied);
                    current.AsSpan(_currentChunkOffset, toCopy).CopyTo(destination[copied..]);
                    copied += toCopy;
                    _currentChunkOffset += toCopy;
                    if (_currentChunkOffset >= current.Length)
                    {
                        _currentChunk = null;
                        _currentChunkOffset = 0;
                    }
                    continue;
                }

                if (IsConnectionLostNext() || !_channel.Reader.TryRead(out var chunk))
                    break;

                _currentChunk = chunk;
                _currentChunkOffset = 0;
            }
            return copied;
        }

        /// <summary>
        /// Channel'dan keyingi bo'lakni kutadi va joriy bo'lak qiladi. <paramref name="token"/> —
        /// chaqiruvchining timeout bilan birlashtirilgan tokeni.
        /// </summary>
        private async ValueTask WaitNextChunkAsync(CancellationToken token, bool throwOnEmpty = true)
        {
            // Belgi avvalroq iste'mol qilingan bo'lsa (bitta o'qish xato bilan tugagan), keyingilari ham kutmaydi
            if (_connectionLost is not null && !_channel.Reader.TryPeek(out _))
                throw ConnectionLostError();

            var chunk = await _channel.Reader.ReadAsync(token).ConfigureAwait(false);
            if (ReferenceEquals(chunk, ConnectionLostMarker))
                throw ConnectionLostError();
            // Bayt bo'yicha o'qishda bo'sh bo'lak avvalgidek "javob yo'q" deb hisoblanadi;
            // blokli o'qishda esa e'tiborsiz qoldiriladi (avvalgi ReadFromDataAsync xulqi).
            if (chunk.Length == 0 && throwOnEmpty)
                throw new TimeoutException("Empty chunk received");
            _currentChunk = chunk;
            _currentChunkOffset = 0;
        }

        /// <summary>Timeout tokeni bekor bo'lgan bo'lsa TimeoutException; tashqi bekor qilish esa OCE bo'lib qoladi.</summary>
        private static bool IsTimeout(CancellationTokenSource timeoutCts, CancellationToken external)
            => timeoutCts.IsCancellationRequested && !external.IsCancellationRequested;

        private byte Convert7E1(byte b) => Use7E1 ? Converters.ConvertTo7Bit(b) : b;

        // ====================== ASINXRON READ ======================
        public virtual ValueTask<int> ReadAsync(byte[] data, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(data);
            if (data.Length == 0)
                return ValueTask.FromResult(0);

            // Tez yo'l: kerakli baytlarning hammasi buferda
            int copied = CopyBuffered(data);
            if (copied == data.Length)
            {
                if (Use7E1) Converters.ConvertTo7Bit(data.AsSpan());
                return ValueTask.FromResult(copied);
            }

            return ReadRemainingAsync(data, copied, ct);
        }

        private async ValueTask<int> ReadRemainingAsync(byte[] data, int received, CancellationToken ct)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(OperationTimeoutMs);
            try
            {
                while (received < data.Length)
                {
                    await WaitNextChunkAsync(cts.Token, throwOnEmpty: false).ConfigureAwait(false);
                    received += CopyBuffered(data.AsSpan(received));
                }
            }
            catch (OperationCanceledException) when (IsTimeout(cts, ct))
            {
                _currentChunk = null;
                _currentChunkOffset = 0;
                throw new TimeoutException($"Timeout: {received}/{data.Length} bayt o'qildi.");
            }

            if (Use7E1) Converters.ConvertTo7Bit(data.AsSpan());
            return received;
        }

        public virtual ValueTask<byte> ReadAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (TryReadBufferedByte(out var b))
                return ValueTask.FromResult(Convert7E1(b));

            return ReadByteSlowAsync(ct);
        }

        private async ValueTask<byte> ReadByteSlowAsync(CancellationToken ct)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(OperationTimeoutMs);
            try
            {
                byte b;
                while (!TryReadBufferedByte(out b))
                    await WaitNextChunkAsync(cts.Token).ConfigureAwait(false);
                return Convert7E1(b);
            }
            catch (OperationCanceledException) when (IsTimeout(cts, ct))
            {
                throw new TimeoutException("Timeout while reading a byte from stream.");
            }
        }

        // ====================== READ UNTIL ======================
        public virtual byte[] ReadUntil(string str) => ReadUntilAsync(str).GetAwaiter().GetResult();
        public virtual Task<byte[]> ReadUntilAsync(string str)
            => ReadUntilAsync(Encoding.ASCII.GetBytes(str));

        public virtual byte[] ReadUntil(char ch) => ReadUntilAsync(ch).GetAwaiter().GetResult();
        public virtual Task<byte[]> ReadUntilAsync(char ch)
            => ReadUntilAsync(Encoding.ASCII.GetBytes([ch]));

        public virtual byte[] ReadUntil(byte searchByte) => ReadUntilAsync([searchByte]).GetAwaiter().GetResult();
        public virtual Task<byte[]> ReadUntilAsync(byte searchByte)
            => ReadUntilAsync([searchByte]);

        public virtual byte[] ReadUntil(byte[] searchBytes) => ReadUntilAsync(searchBytes).GetAwaiter().GetResult();

        /// <summary>
        /// <paramref name="searchBytes"/> ketma-ketligi uchraguncha o'qiydi (u ham natijaga kiradi).
        /// Butun operatsiya uchun bitta timeout (<see cref="OperationTimeout"/>) — avvalgidek.
        /// </summary>
        public virtual async Task<byte[]> ReadUntilAsync(byte[] searchBytes, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(searchBytes);
            if (searchBytes.Length == 0)
                throw new ArgumentException("searchBytes cannot be empty", nameof(searchBytes));

            var buffer = new ArrayBufferWriterLite(256);
            var matchIndex = 0;
            CancellationTokenSource? cts = null;

            try
            {
                while (true)
                {
                    byte b;
                    if (!TryReadBufferedByte(out b))
                    {
                        if (cts is null)
                        {
                            cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            cts.CancelAfter(OperationTimeoutMs);
                        }
                        do
                        {
                            await WaitNextChunkAsync(cts.Token).ConfigureAwait(false);
                        } while (!TryReadBufferedByte(out b));
                    }

                    b = Convert7E1(b);
                    buffer.Add(b);

                    if (b == searchBytes[matchIndex])
                    {
                        matchIndex++;
                        if (matchIndex == searchBytes.Length)
                            return buffer.ToArray();
                    }
                    else
                    {
                        matchIndex = b == searchBytes[0] ? 1 : 0;
                    }
                }
            }
            catch (OperationCanceledException) when (cts is not null && IsTimeout(cts, ct))
            {
                throw new TimeoutException("Timeout while reading a byte from stream.");
            }
            finally
            {
                cts?.Dispose();
            }
        }

        /// <summary>O'sib boruvchi bayt buferi (ReadUntil uchun) — har bayt uchun allocation yo'q.</summary>
        private struct ArrayBufferWriterLite(int capacity)
        {
            private byte[] _buffer = new byte[capacity];
            private int _count;

            public void Add(byte b)
            {
                if (_count == _buffer.Length)
                    Array.Resize(ref _buffer, _buffer.Length * 2);
                _buffer[_count++] = b;
            }

            public readonly byte[] ToArray() => _buffer.AsSpan(0, _count).ToArray();
        }

        // ====================== YOZISH ======================
        public abstract void Write(byte[] data);
        public abstract Task WriteAsync(byte[] data);

        // ====================== ULANISH ======================
        public abstract void Connect();
        public abstract Task ConnectAsync();

        /// <summary>Bekor qilinadigan ulanish. Standart implementatsiya <see cref="ConnectAsync()"/> ni kutadi.</summary>
        public virtual Task ConnectAsync(CancellationToken cancellationToken)
            => ConnectAsync().WaitAsync(cancellationToken);

        public abstract void Close();
        public abstract Task CloseAsync();

        // ====================== DISPOSE ======================
        public virtual ValueTask DisposeAsync()
        {
            _channel.Writer.TryComplete();
            GC.SuppressFinalize(this);
            return ValueTask.CompletedTask;
        }
    }
}
