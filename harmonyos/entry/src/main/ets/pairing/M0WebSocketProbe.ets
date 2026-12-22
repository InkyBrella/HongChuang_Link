/**
 * @file M0 阶段 WebSocket 连通性探针模块。
 * 将配对 CA 证书写入应用沙箱临时文件后，向 Windows 端控制通道发起
 * WSS 连接，完成 TLS 握手证书校验与固定探针消息的回显校验，
 * 并以中文描述返回探测结果。
 */
import { cryptoFramework } from '@kit.CryptoArchitectureKit';
import { fileIo } from '@kit.CoreFileKit';
import { util } from '@kit.ArkTS';
import { webSocket } from '@kit.NetworkKit';

const probeMessage = 'HongChuang-Link M0 WSS probe';

function toHexPrefix(bytes: Uint8Array): string {
  let hex = '';
  for (let index = 0; index < bytes.length; index++) {
    hex += bytes[index].toString(16).padStart(2, '0');
    if (hex.length >= 16) {
      break;
    }
  }
  return hex.substring(0, 16);
}

/**
 * 探测目标端点的 WSS 连通性：校验 CA 格式、完成 TLS 握手并验证回显消息一致。
 */
export async function testM0ControlWebSocket(
  address: string,
  port: string,
  caDer: string,
  filesDir: string
): Promise<string> {
  const normalizedCa = caDer.replace(/\s/g, '');
  if (normalizedCa.length === 0 || normalizedCa.length % 4 !== 0 ||
    !/^[A-Za-z0-9+/]+={0,2}$/.test(normalizedCa)) {
    return '请输入有效的 CA Base64 DER。';
  }

  const lines = normalizedCa.match(/.{1,64}/g) ?? [];
  const caPem = '-----BEGIN CERTIFICATE-----\n' + lines.join('\n') +
    '\n-----END CERTIFICATE-----\n';
  const caBytes = new util.TextEncoder().encodeInto(normalizedCa);
  let hashPrefix = '';
  try {
    const md = cryptoFramework.createMd('SHA256');
    await md.update({ data: caBytes });
    const digest = await md.digest();
    hashPrefix = toHexPrefix(digest.data);
  } catch (_) {
    return '无法计算 CA 指纹。';
  }
  const caPath = filesDir + '/m0-probe-ca-' + hashPrefix + '.pem';

  try {
    const file = fileIo.openSync(
      caPath,
      fileIo.OpenMode.CREATE | fileIo.OpenMode.READ_WRITE | fileIo.OpenMode.TRUNC);
    try {
      fileIo.writeSync(file.fd, caPem);
    } finally {
      fileIo.closeSync(file.fd);
    }
  } catch (_) {
    return '无法在应用沙箱中写入 WSS 测试 CA。';
  }

  const socket = webSocket.createWebSocket();
  return await new Promise<string>((resolve) => {
    let finished = false;
    const timeoutId = setTimeout(() => {
      finish('WSS 握手超时，请检查 Wi-Fi、Windows 防火墙和地址。');
    }, 10000);

    const finish = (result: string): void => {
      if (finished) {
        return;
      }
      finished = true;
      clearTimeout(timeoutId);
      resolve(result);
      socket.close({ code: 1000, reason: 'M0 probe complete' }).catch(() => {});
    };

    socket.on('open', async () => {
      try {
        await socket.send(probeMessage);
      } catch (_) {
        finish('WSS 已连接，但测试消息发送失败。');
      }
    });
    socket.on('message', (error, data) => {
      if (error !== undefined && error !== null) {
        finish('WSS 测试消息接收失败。');
        return;
      }
      finish(data === probeMessage
        ? 'WSS 证书校验和消息往返成功。'
        : 'WSS 已连接，但返回内容不符合预期。');
    });
    socket.on('error', () => {
      finish('WSS/TLS 连接失败，请核对 CA、IP 地址和端口。');
    });
    socket.on('close', () => {
      if (!finished) {
        finish('WSS 在返回测试消息前已关闭。');
      }
    });

    socket.connect(
      'wss://' + address + ':' + port + '/m0/control-probe',
      { caPath: caPath, proxy: 'no-proxy' }
    ).then((created) => {
      if (!created) {
        finish('WSS 连接请求未能创建。');
      }
    }).catch(() => {
      finish('WSS/TLS 连接失败，请核对 CA、IP 地址和端口。');
    });
  });
}
