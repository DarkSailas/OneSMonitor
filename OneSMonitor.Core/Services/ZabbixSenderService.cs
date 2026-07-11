using System.IO.Compression;
using System.Net.Sockets;
using System.Text;
using Newtonsoft.Json;
using Microsoft.Extensions.Logging;

namespace OneSMonitor.Core.Services;

public interface IZabbixSender
{
    Task<bool> SendMetricAsync(string host, string key, object value);

    /// <param name="enableCompression">Сжать payload через zlib (флаг ZBXD 0x04). Поддерживается Zabbix 3.4+.</param>
    Task<(bool Success, long SizeBytes)> SendBatchMetricsAsync(
        string host,
        IEnumerable<(string Key, object Value)> metrics,
        bool enableCompression = false);
}

public class ZabbixSenderService(string zabbixServer, int zabbixPort, ILogger<ZabbixSenderService> logger)
    : IZabbixSender, IAsyncDisposable
{
    private readonly string _zabbixServer = zabbixServer;
    private readonly int _zabbixPort = zabbixPort;
    private readonly ILogger<ZabbixSenderService> _logger = logger;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public async Task<bool> SendMetricAsync(string host, string key, object value)
    {
        var res = await SendBatchMetricsAsync(host, [(key, value)]);
        return res.Success;
    }

    public async Task<(bool Success, long SizeBytes)> SendBatchMetricsAsync(
        string host,
        IEnumerable<(string Key, object Value)> metrics,
        bool enableCompression = false)
    {
        await _sendLock.WaitAsync();
        try
        {
            var payload = new
            {
                request = "sender data",
                data = metrics.Select(m => new { @host = host, key = m.Key, value = m.Value?.ToString() }).ToArray()
            };

            byte[] body = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(payload));
            byte[] packet = BuildPacket(body, enableCompression);

            using var client = new TcpClient { SendTimeout = 10_000, ReceiveTimeout = 10_000 };
            await client.ConnectAsync(_zabbixServer, _zabbixPort);
            using var stream = client.GetStream();

            await stream.WriteAsync(packet);

            // Читаем заголовок ответа (всегда 13 байт: ZBXD[4] + flags[1] + len[8] или compLen[4] + origLen[4])
            byte[] responseHeader = new byte[13];
            int totalRead = 0;
            while (totalRead < 13)
            {
                int r = await stream.ReadAsync(responseHeader.AsMemory(totalRead, 13 - totalRead));
                if (r <= 0) break;
                totalRead += r;
            }

            if (totalRead < 13)
            {
                _logger.LogWarning("Zabbix вернул неполный заголовок ({read}/13 байт) при compressedMode={c}. Возможно, сервер не поддерживает сжатие.", totalRead, enableCompression);
                return (false, packet.Length);
            }

            // Байт флагов: 0x01 — обычный ответ (LE64 datalen), 0x04 — сжатый (LE32 compLen + LE32 origLen)
            byte responseFlags = responseHeader[4];
            long dataLen;
            if (responseFlags == 0x04)
            {
                // Zabbix ответил сжатым форматом: LE32 compressedLen в байтах 5-8 заголовка
                dataLen = BitConverter.ToUInt32(responseHeader, 5);
            }
            else
            {
                // Стандартный ответ: LE64 datalen в байтах 5-12 заголовка
                dataLen = BitConverter.ToInt64(responseHeader, 5);
            }

            if (dataLen is <= 0 or > 50 * 1024 * 1024) // Проверка разумного размера ответа (до 50 МБ)
            {
                _logger.LogWarning("Zabbix вернул подозрительную длину ответа {len} (flags=0x{f:X2}, compressed={c}). Игнорируем тело.", dataLen, responseFlags, enableCompression);
                return (totalRead == 13, packet.Length);
            }

            byte[] bodyBuf = new byte[dataLen];
            int bodyTotalRead = 0;
            while (bodyTotalRead < dataLen)
            {
                int r = await stream.ReadAsync(bodyBuf.AsMemory(bodyTotalRead, (int)dataLen - bodyTotalRead));
                if (r <= 0) break;
                bodyTotalRead += r;
            }

            bool success = bodyTotalRead == dataLen;

            // Логируем ответ Zabbix для диагностики
            var responseText = Encoding.UTF8.GetString(bodyBuf, 0, bodyTotalRead);
            if (success && responseText.Contains("\"success\""))
                _logger.LogDebug("Zabbix OK ({size} байт, compressed={c}): {resp}", bodyTotalRead, enableCompression, responseText);
            else
                _logger.LogWarning("Zabbix ответ (compressed={c}, flags=0x{f:X2}): {resp}", enableCompression, responseFlags, responseText);

            return (success && responseText.Contains("\"success\""), packet.Length);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Ошибка отправки метрик в Zabbix {server}:{port}", _zabbixServer, _zabbixPort);
            return (false, 0);
        }
        finally
        {
            _sendLock.Release();
        }
    }


    /// <summary>
    /// Формирует ZBXD-пакет по протоколу Zabbix.
    /// Без сжатия: ZBXD | 0x01 | LE64(длина) | тело
    /// Со сжатием: ZBXD | 0x04 | LE32(сжатая_длина) | LE32(исходная_длина) | сжатое_тело
    /// Заголовок в обоих случаях = 13 байт.
    /// Протокол Zabbix 3.4+: https://www.zabbix.com/documentation/current/en/manual/appendix/protocols/header_datalen
    /// </summary>
    private static byte[] BuildPacket(byte[] body, bool compress)
    {
        const byte FlagNormal     = 0x01; // Флаг обычного (несжатого) пакета
        const byte FlagCompressed = 0x04; // Флаг сжатого пакета (zlib)

        ReadOnlySpan<byte> signature = "ZBXD"u8;

        if (!compress)
        {
            // 4 (ZBXD) + 1 (флаг) + 8 (LE64 длина) = 13 байт заголовка
            var pkt = new byte[13 + body.Length];
            signature.CopyTo(pkt);
            pkt[4] = FlagNormal;
            BitConverter.TryWriteBytes(pkt.AsSpan(5), (long)body.Length); // LE64
            body.CopyTo(pkt, 13);
            return pkt;
        }

        byte[] compressed = ZlibCompress(body);

        // Заголовок сжатого пакета: ZBXD(4) + флаг(1) + LE32(сжатая_длина)(4) + LE32(исходная_длина)(4) = 13 байт
        var cpkt = new byte[13 + compressed.Length];
        signature.CopyTo(cpkt);
        cpkt[4] = FlagCompressed;
        BitConverter.TryWriteBytes(cpkt.AsSpan(5), (int)compressed.Length);  // LE32 — compressed
        BitConverter.TryWriteBytes(cpkt.AsSpan(9), (int)body.Length);         // LE32 — original
        compressed.CopyTo(cpkt, 13);
        return cpkt;
    }

    /// <summary>Сжатие zlib: 2-байтовый заголовок (0x78 0x9C) + DEFLATE + контрольная сумма Adler-32.</summary>
    private static byte[] ZlibCompress(byte[] input)
    {
        using var output = new MemoryStream();
        // Магический заголовок zlib: CMF=0x78 (deflate, окно 32K), FLG=0x9C
        output.WriteByte(0x78);
        output.WriteByte(0x9C);

        using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true))
            deflate.Write(input, 0, input.Length);

        // Контрольная сумма Adler-32 (big-endian)
        uint adler = Adler32(input);
        output.WriteByte((byte)(adler >> 24));
        output.WriteByte((byte)(adler >> 16));
        output.WriteByte((byte)(adler >> 8));
        output.WriteByte((byte)adler);

        return output.ToArray();
    }

    private static uint Adler32(ReadOnlySpan<byte> data) // Вычисление контрольной суммы Adler-32
    {
        const uint mod = 65521;
        uint s1 = 1, s2 = 0;
        foreach (byte b in data)
        {
            s1 = (s1 + b) % mod;
            s2 = (s2 + s1) % mod;
        }
        return (s2 << 16) | s1;
    }

    public ValueTask DisposeAsync()
    {
        _sendLock.Dispose();
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }
}
