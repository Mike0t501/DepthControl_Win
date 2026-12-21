using System.IO.Ports;
using System.Runtime.CompilerServices;
using DepthControl.Core;

namespace DepthControl.Prescription;

/// <summary>Read-only NMEA connection, independent of the USB-CAN adapter.</summary>
public sealed class SerialGnssSource(string portName, int baudRate) : IGnssSource
{
    public GnssSourceKind Kind => GnssSourceKind.Serial;

    public static string[] GetPortNames() =>
        SerialPort.GetPortNames().OrderBy(name => name.Length).ThenBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();

    public async IAsyncEnumerable<GnssFix> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(portName) || baudRate <= 0)
            throw new ArgumentException("请选择定位串口并设置有效的波特率。");

        // The Windows serial driver may not cancel an outstanding BaseStream.ReadAsync.
        // Bound the synchronous read instead, and keep it off the WPF dispatcher.
        using var port = new SerialPort(portName.Trim(), baudRate, Parity.None, 8, StopBits.One) { ReadTimeout = 150 };
        await Task.Run(port.Open, cancellationToken).ConfigureAwait(false);
        byte[] buffer = new byte[4096];
        var parser = new NmeaRmcParser();
        while (true)
        {
            int count = await Task.Run(ReadChunk, cancellationToken).ConfigureAwait(false);
            if (count == 0) throw new EndOfStreamException("GNSS 串口已断开。");
            foreach (var fix in parser.Feed(buffer.AsSpan(0, count)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return fix;
            }
        }

        int ReadChunk()
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try { return port.Read(buffer, 0, buffer.Length); }
                catch (TimeoutException)
                {
                    // Loss of fixes is timed independently by the prescription runner.
                }
            }
        }
    }
}
