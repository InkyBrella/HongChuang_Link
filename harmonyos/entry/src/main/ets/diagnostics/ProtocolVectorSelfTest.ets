/**
 * @file 跨平台协议固定测试向量自校验模块。
 *
 * 内嵌 protocol/test-vectors/auth-and-sas-v1.json 的只读测试向量，
 * 校验 HarmonyOS 端与 Windows 端共享的密码学原语与线级二进制编解码行为一致，
 * 覆盖 SAS 承诺哈希、SAS 短认证码、ECDSA P-256 双向挑战与 WS Hello 验签、
 * 32 字节大端媒体帧头编码、投屏拥塞控制状态机共五项校验。
 */

import { cryptoFramework } from '@kit.CryptoArchitectureKit';
import { util } from '@kit.ArkTS';
import { computeSasCode } from '../discovery/PairRequestClient';
import { FLAG_KEY_FRAME, ScreenCongestionController } from '../media/ScreenCongestionController';

/** 自校验报告。 */
export interface VectorSelfTestReport {
  passed: boolean;
  totalChecks: number;
  passedChecks: number;
  details: string[];
}

/** 测试向量：根 CA DER（Base64）。 */
const VECTOR_CA_DER_B64: string = 'SG9uZ0NodWFuZy1MaW5rLVRlc3RWZWN0b3ItUm9vdENBLURFUi12MQ==';
/** 测试向量：服务端 SPKI SHA-256 摘要（Base64）。 */
const VECTOR_SPKI_SHA256_B64: string = 'nYLSHoibYL+SsiZfAbEc0J3zy5MzV/4ddl0+hi9voTU=';
/** 测试向量：客户端实例标识。 */
const VECTOR_CLIENT_INSTANCE_ID: string = 'hm-inst-2026-cscc-vector-01';
/** 测试向量：客户端临时公钥（SPKI，Base64）。 */
const VECTOR_CLIENT_PUBLIC_KEY_B64: string =
  'MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEcPigvacF6xByKvaMSXLvL/ipxQLEVfwwkGu3iq8sOuSOP06KfxpSuf1J1CfTYQymcx9JQ8RtAyRhVuBB6lb+bw==';
/** 测试向量：SAS 盐值 ns（32 字节十六进制）。 */
const VECTOR_NS_HEX: string = '0102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f20';
/** 测试向量：SAS 承诺输入 np（32 字节十六进制）。 */
const VECTOR_NP_HEX: string = 'a1a2a3a4a5a6a7a8a9aaabacadaeafb0b1b2b3b4b5b6b7b8b9babbbcbdbebfc0';
/** 测试向量：SAS 承诺期望 SHA-256（十六进制小写）。 */
const VECTOR_EXPECTED_COMMIT_HEX: string = 'cbc32f41bbb1b704b200067859a90d4c4376e0e34b4669d4120617e555e01e20';
/** 测试向量：SAS 期望 6 位短认证码。 */
const VECTOR_EXPECTED_SAS_CODE: string = '244703';

/** 测试向量：服务端公钥（SPKI，Base64）。 */
const VECTOR_SERVER_SPKI_B64: string =
  'MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE+nJPx5LcpGqvKQmz+zK8YaQs8Gf/QvlRArvHdEhG3im3JMIr2Shbb9vUv0hBnZ8sgAU17fg9WMzhJgIIGx+MQQ==';
/** 测试向量：客户端公钥（SPKI，Base64）。 */
const VECTOR_CLIENT_SPKI_B64: string = VECTOR_CLIENT_PUBLIC_KEY_B64;
/** 测试向量：服务端挑战转录（十六进制）。 */
const VECTOR_SERVER_CHALLENGE_HEX: string =
  '68636c2d7372762d617574682d76310046736a5f6259694c765f7333655a493433754b4a497700102030405060708090a0b0c0d0e0f00102030405060708090a0b0c0d0e0f0011fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210';
/** 测试向量：服务端挑战签名（DER，Base64）。 */
const VECTOR_SERVER_CHALLENGE_SIG_B64: string =
  'MEUCIFZqhNpILlbtzWi5wO0I1LzBs3qJ2ItaPDbPxb6oPBFcAiEAu2xhw3LlZXGdugWww1Et5VkMylvhIVmn3TihuQXghvk=';
/** 测试向量：客户端挑战转录（十六进制）。 */
const VECTOR_CLIENT_CHALLENGE_HEX: string =
  '68636c2d636c692d617574682d76310046736a5f6259694c765f7333655a493433754b4a497700102030405060708090a0b0c0d0e0f00102030405060708090a0b0c0d0e0f0011fedcba9876543210fedcba9876543210fedcba9876543210fedcba98765432109d82d21e889b60bf92b2265f01b11cd09df3cb933357fe1d765d3e862f6fa135';
/** 测试向量：客户端挑战签名（DER，Base64）。 */
const VECTOR_CLIENT_CHALLENGE_SIG_B64: string =
  'MEUCIQCQqA06Bv0PEWfZDsZDPx8d6C56t6R+VUqKeXFvXi2ECgIgNpNUUW4bMvDhUDfPYYKMOg1pSyaG2jzFUaBrigUdIlQ=';
/** 测试向量：WS Hello 转录（十六进制）。 */
const VECTOR_WS_HELLO_HEX: string =
  '68636c2d77732d68656c6c6f2d76310046736a5f6259694c765f7333655a493433754b4a497700102030405060708090a0b0c0d0e0f00102030405060708090a0b0c0d0e0f0011fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210';
/** 测试向量：WS Hello 签名（DER，Base64）。 */
const VECTOR_WS_HELLO_SIG_B64: string =
  'MEQCIEM6WUs7EgKpko4X0cIhKedkYN7Rc4kP4xgMLSXq64IrAiAL1JChMXfoMJb4ChvqC3iSFoYii1M+hFdCUDu0nxVh1w==';

/** 测试向量：媒体帧版本号。 */
const VECTOR_FRAME_VERSION: number = 1;
/** 测试向量：媒体帧标志位。 */
const VECTOR_FRAME_FLAGS: number = 3;
/** 测试向量：媒体帧序号。 */
const VECTOR_FRAME_SEQ: number = 42;
/** 测试向量：采集时间戳（微秒）。 */
const VECTOR_FRAME_CAPTURE_TS_US: bigint = 1734220000123456n;
/** 测试向量：编码完成时间戳（微秒）。 */
const VECTOR_FRAME_ENCODE_DONE_TS_US: bigint = 1734220000128900n;
/** 测试向量：视频宽度。 */
const VECTOR_FRAME_WIDTH: number = 720;
/** 测试向量：视频高度。 */
const VECTOR_FRAME_HEIGHT: number = 1280;
/** 测试向量：旋转角度。 */
const VECTOR_FRAME_ROTATION: number = 90;
/** 测试向量：时域层号。 */
const VECTOR_FRAME_TEMPORAL_LAYER: number = 0;
/** 测试向量：降级等级。 */
const VECTOR_FRAME_DEGRADATION_LEVEL: number = 1;
/** 测试向量：期望线级十六进制（小写）。 */
const VECTOR_FRAME_EXPECTED_WIRE_HEX: string =
  '484c01030000002a000629438f11da40000629438f11ef8402d00500005a0001';

/** 十六进制小写数字表。 */
const HEX_DIGITS: string = '0123456789abcdef';

/** 十六进制字符串转字节数组，要求长度为偶数。 */
function hexToBytes(hex: string): Uint8Array {
  const out = new Uint8Array(hex.length / 2);
  for (let i = 0; i < out.length; i++) {
    out[i] = parseInt(hex.substring(i * 2, i * 2 + 2), 16);
  }
  return out;
}

/** 字节数组转十六进制小写字符串。 */
function bytesToHexLower(bytes: Uint8Array): string {
  let hex = '';
  for (let i = 0; i < bytes.length; i++) {
    const high = (bytes[i] >> 4) & 0x0F;
    const low = bytes[i] & 0x0F;
    hex += HEX_DIGITS.charAt(high) + HEX_DIGITS.charAt(low);
  }
  return hex;
}

/** 将十六进制串首字节按位异或 0x01，用于构造篡改样本。 */
function flipFirstHexByte(hex: string): string {
  const value = (parseInt(hex.substring(0, 2), 16) ^ 0x01) & 0xFF;
  return HEX_DIGITS.charAt((value >> 4) & 0x0F) + HEX_DIGITS.charAt(value & 0x0F) + hex.substring(2);
}

/** 使用指定 P-256 公钥按 ECC256|SHA256 验证消息十六进制与 DER 签名（Base64）。 */
async function verifyEcc256Signature(pubKey: cryptoFramework.PubKey, messageHex: string,
  signatureBase64: string): Promise<boolean> {
  const base64 = new util.Base64Helper();
  const verifier = cryptoFramework.createVerify('ECC256|SHA256');
  await verifier.init(pubKey);
  const messageBlob: cryptoFramework.DataBlob = { data: hexToBytes(messageHex) };
  const signatureBlob: cryptoFramework.DataBlob = { data: base64.decodeSync(signatureBase64) };
  return await verifier.verify(messageBlob, signatureBlob);
}

/** 构造带合法 HL 媒体帧头的 32 字节测试帧，供拥塞控制状态机校验使用。 */
function buildCongestionTestFrame(seq: number, flags: number): ArrayBuffer {
  const frame = new ArrayBuffer(32);
  const view = new DataView(frame);
  view.setUint8(0, 0x48);
  view.setUint8(1, 0x4C);
  view.setUint8(2, 1);
  view.setUint8(3, flags);
  view.setUint32(4, seq, false);
  return frame;
}

/**
 * 执行跨平台固定测试向量自校验，依次完成五项检查并汇总报告。
 */
export async function runCrossPlatformVectorSelfTest(): Promise<VectorSelfTestReport> {
  const totalChecks: number = 5;
  let passedChecks: number = 0;
  const details: string[] = [];

  // 校验 1：SAS 承诺哈希（np 的 SHA-256）
  try {
    const md = cryptoFramework.createMd('SHA256');
    const npBlob: cryptoFramework.DataBlob = { data: hexToBytes(VECTOR_NP_HEX) };
    await md.update(npBlob);
    const digestBlob = await md.digest();
    const commitHex = bytesToHexLower(digestBlob.data);
    if (commitHex === VECTOR_EXPECTED_COMMIT_HEX) {
      passedChecks++;
      details.push(`校验1 SAS承诺哈希：通过（SHA-256=${commitHex}）`);
    } else {
      details.push(`校验1 SAS承诺哈希：失败（期望=${VECTOR_EXPECTED_COMMIT_HEX}，实际=${commitHex}）`);
    }
  } catch (error) {
    details.push(`校验1 SAS承诺哈希：异常（${error}）`);
  }

  // 校验 2：SAS 6 位短认证码
  try {
    const sasCode = await computeSasCode(VECTOR_CA_DER_B64, VECTOR_SPKI_SHA256_B64, VECTOR_CLIENT_INSTANCE_ID,
      VECTOR_CLIENT_PUBLIC_KEY_B64, hexToBytes(VECTOR_NS_HEX), hexToBytes(VECTOR_NP_HEX));
    if (sasCode === VECTOR_EXPECTED_SAS_CODE) {
      passedChecks++;
      details.push(`校验2 SAS短认证码：通过（SAS=${sasCode}）`);
    } else {
      details.push(`校验2 SAS短认证码：失败（期望=${VECTOR_EXPECTED_SAS_CODE}，实际=${sasCode}）`);
    }
  } catch (error) {
    details.push(`校验2 SAS短认证码：异常（${error}）`);
  }

  // 校验 3：ECDSA P-256 双向挑战与 WS Hello 验签（含篡改样本必须被拒绝）
  try {
    const base64 = new util.Base64Helper();
    const keyGen = cryptoFramework.createAsyKeyGenerator('ECC256');
    const serverPubBlob: cryptoFramework.DataBlob = { data: base64.decodeSync(VECTOR_SERVER_SPKI_B64) };
    const clientPubBlob: cryptoFramework.DataBlob = { data: base64.decodeSync(VECTOR_CLIENT_SPKI_B64) };
    const serverKeys = await keyGen.convertKey(serverPubBlob, null);
    const clientKeys = await keyGen.convertKey(clientPubBlob, null);

    const serverChallengeOk = await verifyEcc256Signature(serverKeys.pubKey, VECTOR_SERVER_CHALLENGE_HEX,
      VECTOR_SERVER_CHALLENGE_SIG_B64);
    const clientChallengeOk = await verifyEcc256Signature(clientKeys.pubKey, VECTOR_CLIENT_CHALLENGE_HEX,
      VECTOR_CLIENT_CHALLENGE_SIG_B64);
    const wsHelloOk = await verifyEcc256Signature(serverKeys.pubKey, VECTOR_WS_HELLO_HEX,
      VECTOR_WS_HELLO_SIG_B64);

    let tamperedVerified = true;
    try {
      tamperedVerified = await verifyEcc256Signature(clientKeys.pubKey,
        flipFirstHexByte(VECTOR_CLIENT_CHALLENGE_HEX), VECTOR_CLIENT_CHALLENGE_SIG_B64);
    } catch (error) {
      tamperedVerified = false;
    }

    if (serverChallengeOk && clientChallengeOk && wsHelloOk && !tamperedVerified) {
      passedChecks++;
      details.push(`校验3 ECDSA双向挑战与WS Hello验签：通过（服务端挑战=${serverChallengeOk}，` +
        `客户端挑战=${clientChallengeOk}，WS Hello=${wsHelloOk}，篡改样本拒绝=${!tamperedVerified}）`);
    } else {
      details.push(`校验3 ECDSA双向挑战与WS Hello验签：失败（服务端挑战=${serverChallengeOk}，` +
        `客户端挑战=${clientChallengeOk}，WS Hello=${wsHelloOk}，篡改样本误通过=${tamperedVerified}）`);
    }
  } catch (error) {
    details.push(`校验3 ECDSA双向挑战与WS Hello验签：异常（${error}）`);
  }

  // 校验 4：32 字节大端媒体帧头编码
  try {
    const buffer = new ArrayBuffer(32);
    const view = new DataView(buffer);
    view.setUint8(0, 0x48);
    view.setUint8(1, 0x4C);
    view.setUint8(2, VECTOR_FRAME_VERSION);
    view.setUint8(3, VECTOR_FRAME_FLAGS);
    view.setUint32(4, VECTOR_FRAME_SEQ, false);
    view.setBigInt64(8, VECTOR_FRAME_CAPTURE_TS_US, false);
    view.setBigInt64(16, VECTOR_FRAME_ENCODE_DONE_TS_US, false);
    view.setUint16(24, VECTOR_FRAME_WIDTH, false);
    view.setUint16(26, VECTOR_FRAME_HEIGHT, false);
    view.setUint16(28, VECTOR_FRAME_ROTATION, false);
    view.setUint8(30, VECTOR_FRAME_TEMPORAL_LAYER);
    view.setUint8(31, VECTOR_FRAME_DEGRADATION_LEVEL);
    const wireHex = bytesToHexLower(new Uint8Array(buffer));
    if (wireHex === VECTOR_FRAME_EXPECTED_WIRE_HEX) {
      passedChecks++;
      details.push(`校验4 媒体帧头大端编码：通过（wire=${wireHex}）`);
    } else {
      details.push(`校验4 媒体帧头大端编码：失败（期望=${VECTOR_FRAME_EXPECTED_WIRE_HEX}，实际=${wireHex}）`);
    }
  } catch (error) {
    details.push(`校验4 媒体帧头大端编码：异常（${error}）`);
  }

  // 校验 5：ScreenCongestionController 拥塞控制状态机
  try {
    const nowMs = 1000;
    const controller = new ScreenCongestionController(4000000, true, 4, true);

    // 窗口空闲：首帧允许入队并发出
    controller.enqueueEncodedFrame(buildCongestionTestFrame(1, FLAG_KEY_FRAME), nowMs);
    const firstSendable = controller.popSendableFrames(nowMs);
    const allowOk = firstSendable.length === 1;

    // 依次发满在途窗口（seq 2..4）
    controller.enqueueEncodedFrame(buildCongestionTestFrame(2, 0), nowMs);
    controller.popSendableFrames(nowMs);
    controller.enqueueEncodedFrame(buildCongestionTestFrame(3, 0), nowMs);
    controller.popSendableFrames(nowMs);
    controller.enqueueEncodedFrame(buildCongestionTestFrame(4, 0), nowMs);
    controller.popSendableFrames(nowMs);

    // 在途打满后：第 5 帧必须被阻断在待发队列，不允许发送
    controller.enqueueEncodedFrame(buildCongestionTestFrame(5, 0), nowMs);
    const blockedSendable = controller.popSendableFrames(nowMs);
    const blockOk = blockedSendable.length === 0 && controller.pendingQueue.length === 1;

    // 队列积压至 4 帧且在途打满：必须进入等级 3、清空队列并请求关键帧
    controller.enqueueEncodedFrame(buildCongestionTestFrame(6, 0), nowMs);
    controller.enqueueEncodedFrame(buildCongestionTestFrame(7, 0), nowMs);
    const level3Action = controller.enqueueEncodedFrame(buildCongestionTestFrame(8, 0), nowMs);
    const degradeOk = level3Action.changed && level3Action.level === 3 && level3Action.requestKeyFrame
      && controller.keyFrameRequests === 1;

    // 等待关键帧期间：非关键帧必须被丢弃并计数，关键帧恢复正常入队
    controller.enqueueEncodedFrame(buildCongestionTestFrame(9, 0), nowMs);
    controller.enqueueEncodedFrame(buildCongestionTestFrame(10, 0), nowMs);
    controller.enqueueEncodedFrame(buildCongestionTestFrame(11, FLAG_KEY_FRAME), nowMs);
    const dropOk = controller.droppedFrames === 6 && !controller.awaitingKeyFrame
      && controller.pendingQueue.length === 1;

    if (allowOk && blockOk && degradeOk && dropOk) {
      passedChecks++;
      details.push(`校验5 拥塞控制状态机：通过（窗口内放行=${allowOk}，在途满阻断=${blockOk}，` +
        `L3降级=${degradeOk}，丢帧计数=${controller.droppedFrames}，关键帧请求=${controller.keyFrameRequests}）`);
    } else {
      details.push(`校验5 拥塞控制状态机：失败（窗口内放行=${allowOk}，在途满阻断=${blockOk}，` +
        `L3降级=${degradeOk}，丢帧/关键帧处理=${dropOk}，丢帧计数=${controller.droppedFrames}）`);
    }
  } catch (error) {
    details.push(`校验5 拥塞控制状态机：异常（${error}）`);
  }

  const report: VectorSelfTestReport = {
    passed: passedChecks === totalChecks,
    totalChecks: totalChecks,
    passedChecks: passedChecks,
    details: details
  };
  return report;
}
