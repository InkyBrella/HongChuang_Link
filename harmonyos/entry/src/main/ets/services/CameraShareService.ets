/**
 * @file 拍照直传服务：调用系统相机 Picker（免申请 CAMERA 敏感权限）。
 * 拍完照片后直接送入现有多文件上传队列直传默认电脑收件箱。
 */
import { common } from '@kit.AbilityKit';
import { camera, cameraPicker } from '@kit.CameraKit';

export interface CameraCaptureResult {
  captured: boolean;
  uri: string;
  message: string;
}

export async function capturePhotoForUpload(context: common.Context): Promise<CameraCaptureResult> {
  try {
    const profile: cameraPicker.PickerProfile = {
      cameraPosition: camera.CameraPosition.CAMERA_POSITION_BACK
    };
    const result: cameraPicker.PickerResult = await cameraPicker.pick(
      context,
      [cameraPicker.PickerMediaType.PHOTO],
      profile
    );
    if (result.resultCode === 0 && typeof result.resultUri === 'string' && result.resultUri.length > 0) {
      return {
        captured: true,
        uri: result.resultUri,
        message: '已拍摄照片，正在直传电脑。'
      };
    }
    return {
      captured: false,
      uri: '',
      message: '已取消拍照。'
    };
  } catch (error) {
    const msg = error instanceof Error ? error.message : '无法启动系统相机';
    return {
      captured: false,
      uri: '',
      message: `无法拍照直传：${msg}`
    };
  }
}
