using Psxbox.Utils;
using System.IO.Ports;

namespace Psxbox.Streams;

/// <summary>
/// Serial port stream'i. Qabul qilish <see cref="TcpStream"/> dagidek bitta asinxron sikl
/// (<see cref="SerialPort.BaseStream"/>.ReadAsync) orqali: bo'laklar channel'ga qat'iy tartibda
/// tushadi. Avvalgi <c>DataReceived</c> hodisasi thread pool'da parallel chaqirilishi va umumiy
/// buferni bo'lishi mumkin edi; yozish esa <c>Task.Run(SerialPort.Write)</c> bilan pool thread'ini
/// past baud tezligida bloklardi — endi ikkalasi ham haqiqiy async I/O.
/// </summary>
public class SerialStream(string portName,
                          int baudRate = 9600,
                          Parity parity = Parity.None,
                          int dataBits = 8,
                          StopBits stopBits = StopBits.One,
                          int timeOut = 1000,
                          bool use7E1 = false) : BaseStream(timeOut, use7E1)
{
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private SerialPort? _serialPort;
    private CancellationTokenSource? _receiveCts;
    private Task? _receiveLoop;

    public override string Name => "Serial Stream";
    public override bool IsConnected => _serialPort?.IsOpen ?? false;

    // Avvalgidek faqat saqlanadi: yangi qiymat keyingi ConnectAsync'da (parametr o'zgargani uchun port qayta ochiladi) qo'llanadi
    public int BaudRate { get => baudRate; set => baudRate = value; }
    public Parity Parity { get => parity; set => parity = value; }
    public int DataBits { get => dataBits; set => dataBits = value; }
    public StopBits StopBits { get => stopBits; set => stopBits = value; }
    public bool DtrEnable
    {
        get => _serialPort?.DtrEnable ?? false;
        set { if (_serialPort != null) _serialPort.DtrEnable = value; }
    }
    public bool RtsEnable
    {
        get => _serialPort?.RtsEnable ?? false;
        set { if (_serialPort != null) _serialPort.RtsEnable = value; }
    }

    public override void Close() => CloseAsync().GetAwaiter().GetResult();

    public override async Task CloseAsync()
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await ClosePortCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public override void Connect() => ConnectAsync().GetAwaiter().GetResult();

    public override Task ConnectAsync() => ConnectAsync(CancellationToken.None);

    public override async Task ConnectAsync(CancellationToken cancellationToken)
    {
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_serialPort is { IsOpen: true }
                && _serialPort.BaudRate == baudRate
                && _serialPort.Parity == parity
                && _serialPort.DataBits == dataBits
                && _serialPort.StopBits == stopBits)
            {
                return;
            }

            await ClosePortCoreAsync().ConfigureAwait(false);

            var port = new SerialPort
            {
                PortName = portName,
                BaudRate = baudRate,
                Parity = parity,
                DataBits = dataBits,
                StopBits = stopBits
            };

            // Open() — qisqa, lekin bloklovchi drayver chaqiruvi: pool'da bajaramiz
            await Task.Run(port.Open, cancellationToken).ConfigureAwait(false);

            _serialPort = port;
            _receiveCts = new CancellationTokenSource();
            _receiveLoop = ReceiveLoopAsync(port.BaseStream, _receiveCts.Token);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task ReceiveLoopAsync(Stream baseStream, CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                int read = await baseStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                _channel.Writer.TryWrite(buffer.AsSpan(0, read).ToArray());
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { } // port yopildi
    }

    private async Task ClosePortCoreAsync()
    {
        var port = _serialPort;
        var cts = _receiveCts;
        var loop = _receiveLoop;
        _serialPort = null;
        _receiveCts = null;
        _receiveLoop = null;

        if (cts is not null)
            await cts.CancelAsync().ConfigureAwait(false);

        if (port is not null)
        {
            try
            {
                if (port.IsOpen) port.Close(); // kutilayotgan ReadAsync'ni ham bo'shatadi
            }
            catch (IOException) { }
            port.Dispose();
        }

        if (loop is not null)
        {
            try { await loop.ConfigureAwait(false); } catch { /* sikl o'z xatolarini yutadi */ }
        }
        cts?.Dispose();
    }

    public override void Write(byte[] data) => WriteAsync(data).GetAwaiter().GetResult();

    public override async Task WriteAsync(byte[] data)
    {
        var port = _serialPort;
        if (port is null || !port.IsOpen)
            throw new Exception("Serial port is not open.");

        if (Use7E1)
        {
            Converters.ConvertTo7Bit(data.AsSpan());
        }

        await port.BaseStream.WriteAsync(data).ConfigureAwait(false);
        await port.BaseStream.FlushAsync().ConfigureAwait(false);
    }

    public override void Flush()
    {
        base.Flush();
        try
        {
            _serialPort?.DiscardOutBuffer();
            _serialPort?.DiscardInBuffer();
        }
        catch (InvalidOperationException) { } // port yopiq
    }

    public override async ValueTask DisposeAsync()
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await ClosePortCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
        _lifecycleLock.Dispose();
        GC.SuppressFinalize(this);
        await base.DisposeAsync().ConfigureAwait(false);
    }
}
