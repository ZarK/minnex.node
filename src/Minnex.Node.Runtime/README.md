# Minnex.Node.Runtime

The local model runtime of Minnex Node (roadmap step W1.14). It came from the model engine of Minnex Photos, which switches to this package in W2.24.

- **Devices.** ONNX Runtime with the WebGPU plugin on the graphics adapter (Direct3D 12 on Windows, Vulkan on Linux, Metal on macOS), Core ML on Apple silicon when `MINNEX_MODEL_DEVICE=coreml`, and the CPU. There is no DirectML. ONNX Runtime has no build for macOS on Intel; there, no model runs and the runtime says why.
- **Lanes.** One queue of model work for each device (`ModelLane`): background batches in priority order, preparation work before them, interactive work beside them, and the live lane for open voice and vision sessions. While live work waits or runs, or a session holds the lanes (`ModelRuntime.HoldLive`), no new background batch starts.
- **Sessions.** One place opens and closes ONNX Runtime sessions (`ModelSessions`). A graphics session is checked against the CPU on a fixed input when it opens; a model that disagrees runs on the CPU.
- **Lost device.** When the operating system resets the graphics adapter (on Windows after a GPU timeout, TDR), every WebGPU session fails with "BufferManager::Download ... [Device] is lost", and the WebGPU plugin keeps the lost device for new sessions too. The lane closes its sessions, the plugin is registered again, which makes a new device, and the run is made again on a new session (`WebGpuProvider.MarkLost`, `ModelDeviceLoss`). When the new session is lost too, the batch work runs on the CPU for 5 minutes (`ModelRuntime.GpuLostPause`) and then goes back to the graphics adapter. A lost device never fails an item and needs no restart.
- **Catalog.** Every model is a `minnex.pack/1` manifest of the packs contract (minnex.core `contracts/packs.md`), embedded from `Packs/*.json`, with each file pinned by size and SHA-256 and each URL pinned to an upstream commit. `ModelRegistry` finds a model in the pack store, in the folder `<id>/<version>-<sha8>` under `MINNEX_PACKS_DIR`, the folder the user moved the store to (`packs` in `locations.json`), or the OS default, and loads a file only when its bytes match the pin. The runtime never downloads; the pack store does (W1.15).
- **Batchers.** `ModelBatchRunner` and `ModelRowBatcher` join the rows of concurrent callers into full runs.
- **Speech.** Whisper (`WhisperTranscriber`, with its own log-mel features and greedy decoding), Silero VAD (`SileroVoiceActivity`), and Kokoro (`KokoroVoice`, with misaki's dictionaries and simple spelling rules for other words) run directly on ONNX Runtime on the CPU. No sherpa-onnx or espeak-ng is in Node. Kokoro cannot run on the WebGPU plugin (spike W1.7 b).
- **Models.** SigLIP 2 image and text encoders with their tokenizer, the PP-OCRv6 text reader, the face detector (YuNet), face embedder (AuraFace), face landmarker (MediaPipe) and face alignment, the animal detector (YOLOX-S, cats and dogs) and animal embedder (DINOv2 small) with `AnimalLaneAnalyzer`, the classifier of the sensitivity check (`SensitivityDetector`), and text embeddings with multilingual-e5-small (`TextEmbedder`, with its own Unigram tokenizer from spike W1.7 d, `UnigramTokenizer`).

The runtime decodes no files. Callers give it decoded pixels (`RgbPixels`, `BgrPixels`, `FacePicture`), or a decoder for the file helpers.

## Reference tests

`tests/Minnex.Node.Runtime.Tests` checks the installed models against the reference setups of Minnex Photos, whose reference values are copied into `Fixtures/references`, each on the CPU and on the graphics adapter:

- SigLIP 2 base (token ids, input pixels, image and text embeddings, captions) and the sensitivity check on 5 public pictures (`ModelReferenceTests`).
- PP-OCRv6 on 72 public pictures with 514 reference lines (`TextReadingReferenceTests`), and rendered Norwegian lines, blank pictures and a public postcard (`TextReadingTests`).
- YuNet with AuraFace on 18 public pictures with 135 faces, plus 40 people of LFW (`FaceReferenceTests`).
- YOLOX-S with DINOv2 small on pictures of known cats and dogs: the share of pictures with the pet found, and how well the embeddings of one pet tell it from others (same and different pairs, nearest neighbour, best threshold), with the time per picture and per crop on the CPU (`AnimalReferenceTests`, on the CPU only; the graphics adapter is not checked for these two models). The pictures are a folder of `<individual>/*.jpg` in `MINNEX_PETS_TESTDATA`, where an individual's name starts with `cat-` or `dog-`.
- The MediaPipe face landmarker on 2,316 public faces against MediaPipe's own readings: pixels to the byte, eyes closed, smiling and looking at the camera the same on at least 99% of the faces (`FaceExpressionReferenceTests`).
- Face attributes on the same 2,316 faces (`FaceAttributeReferenceTests`). Photos keeps no reference for them, so the check is against MediaPipe's smile, the ages of LFW's grown people, and readings this runtime recorded on the CPU. The recorded readings show when a change moves the attributes, not that they are right.
- Many callers at once on the shared lanes over pictures of the scale corpus: every row of every kind of model work returns to its caller with what one caller alone gets (`ScaleConcurrencyReferenceTests`).
- The installed SigLIP 2, sensitivity check, YuNet and AuraFace files on WebGPU against the CPU on the check input (`WebGpuTests`).
- A real lost device on Windows: the test removes the process's Direct3D 12 device, as an adapter reset does, while sessions are open and while none is, and the work must go on on the graphics adapter (`WebGpuDeviceResetTests`, needs no models). `WebGpuSoak` runs the image, sensitivity, face and text models at full speed for `MINNEX_RUNTIME_SOAK_MINUTES` over the photos in `MINNEX_SOAK_PHOTOS`, removes the device every `MINNEX_SOAK_LOSS_MINUTES` (default 15), and writes the work done, the longest run of each model and the graphics memory each minute to `MINNEX_SOAK_CSV`; no call may fail.

They need the models in a pack store and the public corpora of Photos; without both they print that they did not run, as in CI:

```sh
export MINNEX_PACKS_DIR=/tmp/packs                    # a scratch store, never your own
minnex-node packs install siglip2-base-patch16-224    # and vit-base-sensitivity-detector, pp-ocrv6-small-det,
                                                     # pp-lcnet-x1-0-textline-ori, pp-ocrv6-medium-rec,
                                                     # yunet-2023mar, auraface-glintr100,
                                                     # mediapipe-face-landmarker, multilingual-e5-small,
                                                     # yolox-s-2022nov, dinov2-small
export MINNEX_PHOTOS_TESTDATA=<minnex.photos>/testdata # after the Photos media setup
export MINNEX_PETS_TESTDATA=<folder>                  # <individual>/*.jpg of cats and dogs, for the animal test
dotnet test tests/Minnex.Node.Runtime.Tests
```

With `MINNEX_MODEL_DEVICE=cpu` they stay on the CPU and leave the graphics adapter alone. With `MINNEX_MODEL_DEVICE=webgpu` a missing adapter fails them, and `auto` only says so in the test output. The tests that work the models run one after another. The code without models is tested in every run (`FaceTests`, `AnimalTests`, `TextReadingTests`, `WebGpuTests` and others). The picture stages that use the runtime stay in Minnex Photos with their tests.

## Benchmarks

`ModelBenchmarks` and `FaceExpressionBenchmark` in the test project measure this machine. They need the same packs and corpus, and run only when asked:

```sh
MINNEX_RUNTIME_BENCHMARKS=1 dotnet test tests/Minnex.Node.Runtime.Tests -c Release \
  --filter "FullyQualifiedName~Benchmark" --logger "console;verbosity=detailed"
```

Measured on 30 October 2026 on an NVIDIA RTX 4090 through WebGPU and on the CPU of the same PC (32 logical cores), with 512 medium tiers (512 px) and 128 large tiers (1024 px) of the public scale corpus. Rates are the median of the passes, per second. The stage rates include decoding the tier.

| Work | RTX 4090 | CPU |
|---|---|---|
| SigLIP 2 base, inference, batch 8 | 321 images | 14 images |
| SigLIP 2 base, 4 stage lanes (CPU: 2) | 330 images | 16 images |
| Search query on the CPU, beside image batches, p50 | 25 ms | 29 ms |
| Sensitivity check, inference, batch 32 | 119 images | 4.2 images |
| Sensitivity check, 4 stage lanes (CPU: 1) | 116 images | 4.1 images |
| multilingual-e5-small, 32 rows a run | 3,556 texts | 328 texts |
| detect_faces, 8 stage lanes (CPU: 4) | 89 pictures | 14 pictures |
| read_text, 4 stage lanes (CPU: 1) | 87 pictures | 9.5 pictures |
| Face expressions, whole reading | 7.9 ms a face | 6.1 ms a face |

The face detector and the expressions' face detector run on the CPU on both columns. The CPU rates of detect_faces and read_text come from smaller sets (64 and 16 pictures).

## Models in the catalog

| Pack id | Model | License |
|---|---|---|
| `siglip2-base-patch16-224` | SigLIP 2 base, 224 px (default image model) | Apache-2.0 |
| `vit-base-sensitivity-detector` | The classifier of the sensitivity check (ViT base, 384 px) | Apache-2.0 |
| `yunet-2023mar` | YuNet face detector | MIT |
| `auraface-glintr100` | AuraFace face embeddings | Apache-2.0 |
| `yolox-s-2022nov` | YOLOX-S object detector of the OpenCV Zoo, read for cats and dogs | Apache-2.0 |
| `dinov2-small` | DINOv2 small, embeddings of animal crops (384 values) | Apache-2.0 |
| `sface-2021dec` | SFace face recognition | Apache-2.0 |
| `mediapipe-face-landmarker` | MediaPipe face landmarker | Apache-2.0 |
| `pp-ocrv6-small-det` | PP-OCRv6 text detector | Apache-2.0 |
| `pp-ocrv6-medium-rec` | PP-OCRv6 text recognizer | Apache-2.0 |
| `pp-lcnet-x1-0-textline-ori` | PP-LCNet text-line orientation | Apache-2.0 |
| `multilingual-e5-small` | Multilingual E5 small, text embeddings (384 values) | MIT |
| `caloriek` | CalorieK, food estimate (ONNX export by Minnex, a local install until it is hosted) | MIT |
| `copynce-vits-224` | CopyNCE ViT-S/16 224, copy-detection descriptors (512 values, ONNX export by Minnex, a local install until it is hosted) | Apache-2.0 |
| `minnex-face-age-head-v2` | Minnex Face Age Head v2, multi-scale continuous face age and uncertainty over SigLIP 2 and AuraFace embeddings | CC-BY-NC-4.0 |
| `minnex-face-age-vision-v2` | Minnex Face Age Vision v2, standalone 224 px continuous face age and uncertainty (weight-compressed FP16) | CC-BY-NC-4.0 |
| `whisper-large-v3-turbo` | Whisper large-v3-turbo, int8, speech to text | MIT |
| `whisper-small` | Whisper small, int8, for a computer with less than 12 GB of memory | MIT |
| `silero-vad` | Silero VAD | MIT |
| `kokoro-82m` | Kokoro 82M with five voices and misaki's dictionaries, text to speech | Apache-2.0 |
| `image-tag-labels` | Label lists of open-vocabulary image tags (a data pack) | CC-BY-4.0, Apache-2.0 |

## License

GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later). See [LICENSE](../../LICENSE) and [LICENSING.md](../../LICENSING.md). Each model pack keeps the license of its publisher (the table above).
