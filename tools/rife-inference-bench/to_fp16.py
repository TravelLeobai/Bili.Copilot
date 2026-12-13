import onnx, sys
from onnxconverter_common import float16
src = r'E:\Documents\deepseek-harness\default-workspace\bili-copilot-v2\src\Desktop\BiliCopilot.UI\Assets\libmpv\x64\models\rife_lite.onnx'
dst = r'E:\rife-lab\rife_lite_fp16.onnx'
m = onnx.load(src)
m16 = float16.convert_float_to_float16(m, keep_io_types=True)
onnx.save(m16, dst)
print('saved', dst)
