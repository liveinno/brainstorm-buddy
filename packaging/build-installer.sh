#!/usr/bin/env bash
# Единственный дистрибутив: BrainstormBuddy-Setup-Full.exe (win-x64, с Whisper).
set -euo pipefail
cd "$(dirname "$0")/.."

ISCC="${ISCC:-/c/Users/$USERNAME/AppData/Local/Programs/Inno Setup 6/ISCC.exe}"
WHISPER_NAME="ggml-large-v3-turbo-q5_0.bin"
WHISPER_SRC="artifacts/whisper/$WHISPER_NAME"
# Не используем модель из профиля владельца и не выпускаем урезанный setup.
if [[ ! -f "$WHISPER_SRC" || ! -s "$WHISPER_SRC" ]]; then
  echo "ОШИБКА: для Full нужен непустой файл $WHISPER_SRC. Сборка остановлена." >&2
  exit 3
fi

BB_VER=$(sed -nE 's@^[[:space:]]*<Version>([0-9]+\.[0-9]+\.[0-9]+)</Version>[[:space:]]*$@\1@p' BrainstormBuddy/BrainstormBuddy.csproj)
ISS_VER=$(sed -nE 's/^#define MyAppVersion "([^"]+)"[[:space:]]*$/\1/p' packaging/inno/BrainstormBuddy.iss)
if [[ -z "$BB_VER" || "$BB_VER" != "$ISS_VER" ]]; then
  echo "ОШИБКА: версии приложения и ISS должны совпадать ($BB_VER / $ISS_VER)." >&2
  exit 4
fi
OUT_DIR="${OUT_DIR:-installer-inno}"
mkdir -p "$OUT_DIR"
OUT_WIN=$(cygpath -aw "$OUT_DIR")
# Не раскрываем локальный каталог сборки в CodeView/PDB-метаданных DLL.
SOURCE_ROOT="$(cygpath -aw .)"
PUBLISH_PATH_FLAGS=(-p:DeterministicSourcePaths=true "-p:PathMap=$SOURCE_ROOT=/_/src")
# Удаляем только прежние выходы упаковщика. Не выдаём старый манифест за новый.
rm -f -- "$OUT_DIR"/BrainstormBuddy-Setup-{Lite,Full}.exe "$OUT_DIR"/BrainstormBuddy-Setup-{Lite,Full}-*.bin "$OUT_DIR"/SHA256SUMS.txt

# Чистим целевую папку publish полностью: dotnet publish инкрементален и НЕ удаляет
# файлы, которых больше нет в графе зависимостей. Иначе сироты вроде старого
# onnxruntime.dll (напр. из снятого sherpa-пакета) утекут в инсталлятор и перетрут
# DirectML-сборку — EntryPointNotFound OrtSessionOptionsAppendExecutionProvider_DML.
rm -rf publish/app-inno

echo "[1/4] Публикация self-contained (win-x64)…"
dotnet publish BrainstormBuddy/BrainstormBuddy.csproj -f net10.0-windows10.0.19041 -c Release -r win-x64 \
  --self-contained true -o publish/app-inno --nologo -v minimal "${PUBLISH_PATH_FLAGS[@]}"

# MCP-хост (stdio-процесс, которым пользуются внешние агенты) — самостоятельный
# exe, публикуется В ТУ ЖЕ папку app-inno рядом с основным. Иначе его не будет
# в инсталляторе и входящее подключение агентов не заработает.
dotnet publish BrainstormBuddy.McpHost/BrainstormBuddy.McpHost.csproj -c Release -r win-x64 \
  --self-contained true -o publish/app-inno --nologo -v minimal "${PUBLISH_PATH_FLAGS[@]}"

# Проверяем, что корневой onnxruntime.dll — сборка из DirectML-пакета (с экспортом
# OrtSessionOptionsAppendExecutionProvider_DML). Инкрементальный publish мог оставить
# чужую версию от старых native-пакетов → GPU-режим молча падал бы на CPU.
DML_ORT="${NUGET_PACKAGES:-${HOME:-$USERPROFILE}/.nuget/packages}/microsoft.ml.onnxruntime.directml/1.24.4/runtimes/win-x64/native/onnxruntime.dll"
if [ -f "$DML_ORT" ] && [ -f publish/app-inno/onnxruntime.dll ]; then
  if ! cmp -s "$DML_ORT" publish/app-inno/onnxruntime.dll; then
    echo "ОШИБКА: publish/app-inno/onnxruntime.dll ≠ DirectML-сборка 1.24.4." >&2
    echo "  В каталоге затесался чужой onnxruntime.dll (см. историю: sherpa-onnx 1.28.2)." >&2
    echo "  Пересоберите чисто: rm -rf publish/app-inno && dotnet publish …" >&2
    exit 3
  fi
fi

# Проверяем System.Text.Json/Encodings.Web: на .NET 8 SDK транзитивные 10.0.x
# (через Microsoft.Extensions.AI) при self-contained publish проигрывали
# runtime-pack → в выходе лежала сборка 8.0.0.0 и приложение падало на старте.
# На .NET 10 SDK пиннинг в csproj снят — транзитивные версии совпадают с
# runtime-pack и файлы приходят оттуда; проверку держим: файл должен быть
# версии 10.0.x, не 8.0.x.
for asm in System.Text.Json System.Text.Encodings.Web; do
  f="publish/app-inno/$asm.dll"
  if [ -f "$f" ]; then
    ver=$(powershell -NoProfile -Command "(Get-Item '$f').VersionInfo.FileVersion" | tr -d '\r')
    case "$ver" in
      10.0.*) ;;
      *) echo "ОШИБКА: $f версии $ver, ожидалась 10.0.x." >&2
         echo "  Сборка должна прийти из runtime-pack 10.0.x — иначе приложение упадёт на старте." >&2
         exit 4 ;;
    esac
  fi
done

echo "[2/4] Копирую офлайн-модель GigaAM v3 + лицензии…"
# Бэклог №20: artifacts/ в .gitignore → у свежего клона каталога нет, и cp роняет скрипт.
# Даём понятную ошибку вместо молчаливого падения на set -e.
# GigaAM v3 — дефолтный и единственный встроенный движок (Audio.SttEngine="native3"),
# v2 удалён: без неё свежая установка на чистом ПК ушла бы в remote.
if [ ! -f artifacts/gigaam-v3/v3_e2e_ctc.int8.onnx ] || [ ! -f artifacts/gigaam-v3/v3_e2e_ctc_vocab.txt ]; then
  echo "ОШИБКА: нет модели GigaAM v3 (дефолтный STT-движок)." >&2
  echo "  Положите в artifacts/gigaam-v3/:" >&2
  echo "    v3_e2e_ctc.int8.onnx   — e2e CTC int8 (istupakov/gigaam-v3-onnx)" >&2
  echo "    v3_e2e_ctc_vocab.txt   — BPE-словарь" >&2
  exit 3
fi
mkdir -p publish/app-inno/models
cp -f artifacts/gigaam-v3/v3_e2e_ctc.int8.onnx publish/app-inno/models/
cp -f artifacts/gigaam-v3/v3_e2e_ctc_vocab.txt publish/app-inno/models/
# Движок диаризации Nemotron (nemo-speech бандл + GGUF) — ОБЯЗАТЕЛЬНЫЙ
# (TASK §175: «сборка не должна молча пропускать обязательную модель»,
# «проверь комплектность диаризации»). Раскладку делает packaging/fetch-nemo.sh.
# Отсутствие — жёсткий exit, как у GigaAM выше. Проверяем тот же минимум, что и
# NemotronBundle.IsBundleDir в рантайме: c-shim (P/Invoke) + реализация (его
# зависимость) + хотя бы один ggml-сателлит. Иначе инсталлятор уедет без рабочей
# диаризации, а сборка этого не заметит.
NEMO_GGML=""
for f in artifacts/nemo-speech/ggml*.dll; do
  if [ -f "$f" ]; then NEMO_GGML="$f"; break; fi
done
if [ ! -f artifacts/nemo-speech/nemo_speech_asr_c.dll ] \
   || [ ! -f artifacts/nemo-speech/nemo_speech_asr.dll ] \
   || [ -z "$NEMO_GGML" ]; then
  echo "ОШИБКА: бандл nemo-speech неполный (движок диаризации)." >&2
  echo "  Нужны nemo_speech_asr_c.dll, nemo_speech_asr.dll и ggml-*.dll." >&2
  echo "  Запустите packaging/fetch-nemo.sh → artifacts/nemo-speech/" >&2
  exit 3
fi
mkdir -p publish/app-inno/nemo-speech
cp -f artifacts/nemo-speech/* publish/app-inno/nemo-speech/
echo "      + nemo-speech бандл скопирован ($(ls -1 artifacts/nemo-speech | wc -l) файлов, Nemotron-диаризация)"
# Модель резолвится в models/Nemotron-3-Diarization.q8_0.gguf; исходник лежит в
# artifacts/speaker/ — матчим по glob без учёта регистра (в fetch-nemo.sh тот же
# nocaseglob: артефакт на HF встречается и как Q8_0.GGUF).
GGUF_FOUND=""
shopt -s nocaseglob
for f in artifacts/speaker/Nemotron-3-Diarization.*.gguf; do
  if [ -f "$f" ]; then GGUF_FOUND="$f"; break; fi
done
shopt -u nocaseglob
if [ -z "$GGUF_FOUND" ]; then
  echo "ОШИБКА: нет Nemotron-3-Diarization GGUF в artifacts/speaker/." >&2
  echo "  Положите Nemotron-3-Diarization.q8_0.gguf в artifacts/speaker/." >&2
  exit 3
fi
cp -f "$GGUF_FOUND" publish/app-inno/models/Nemotron-3-Diarization.q8_0.gguf
echo "      + Nemotron-3-Diarization GGUF скопирован"
# THIRD-PARTY-NOTICES кладём в свип publish\* (Source ..\..\THIRD-PARTY... ISCC молча не паковал).
cp -f THIRD-PARTY-NOTICES.txt LICENSE publish/app-inno/

# Browser Relay extension (MV3, unpacked) — обязательная часть поставки:
# ставится в {app}\browser-extension, владелец грузит его через
# chrome://extensions → «Загрузить распакованное» (BB-088).
if [ ! -f browser-extension/manifest.json ]; then
  echo "ОШИБКА: нет browser-extension/manifest.json — расширение обязано поставляться." >&2
  exit 3
fi
mkdir -p publish/app-inno/browser-extension
cp -f browser-extension/* publish/app-inno/browser-extension/

# В публичную поставку входят оба проверенных пользовательских PDF текущей версии.
DOCS=publish/app-inno/docs
MANUALS=publish/app-inno/manuals
rm -rf -- "$DOCS" "$MANUALS"
mkdir -p "$DOCS" "$MANUALS"
# Версия руководств не обязана совпадать с BB_VER: точечный фикс переиспользует
# принятые PDF фиксированной версии. GUIDE_VERSION=<ver> задаёт её явно — без
# переменной берётся BB_VER (старое поведение). Никакого «последнего наличного»:
# отсутствие файла остаётся ошибкой.
GUIDE_VER="${GUIDE_VERSION:-$BB_VER}"
if [[ "$GUIDE_VER" != "$BB_VER" ]]; then
  echo "      Руководства: переиспользуем принятые PDF версии $GUIDE_VER для сборки $BB_VER"
fi
stage_user_guide() {
  local alias=$2 src="docs/manuals/${1}_${GUIDE_VER}.pdf"
  if [[ ! -s "$src" ]]; then
    echo "ОШИБКА: нет руководства текущей версии: $src" >&2
    exit 4
  fi
  cp -- "$src" "$DOCS/"
  cp -- "$src" "$MANUALS/$alias.pdf"
}
stage_user_guide Руководство_пользователя_BrainstormBuddy BrainstormBuddy_User_Guide_RU
stage_user_guide BrainstormBuddy_User_Guide BrainstormBuddy_User_Guide_EN

cp -- "$WHISPER_SRC" "publish/app-inno/models/$WHISPER_NAME"
# E5 опционален. Не поставляем модель без токенизатора.
if [[ -s artifacts/e5/model.onnx && -s artifacts/e5/sentencepiece.bpe.model ]]; then
  mkdir -p publish/app-inno/models/e5
  cp -- artifacts/e5/{model.onnx,sentencepiece.bpe.model} publish/app-inno/models/e5/
  for f in artifacts/e5/{config,tokenizer_config}.json; do
    if [[ -f "$f" ]]; then cp -- "$f" publish/app-inno/models/e5/; fi
  done
else
  echo "      E5 не включён: модель и токенизатор можно скачать из настроек."
fi

# Full runs offline. Never silently produce a setup with no TTS or substitute v4.
silero_dir=artifacts/tts/silero-v56
silero_sha=04cc9b1d08ce38bcaa9d02c488d80d3e6806d17f7eaa7c95982f36a3cbf50b2e
silero_stage=publish/app-inno/models/tts/silero-v56
if [[ ! -f "$silero_dir/v5_6_ru.pt" || $(wc -c < "$silero_dir/v5_6_ru.pt") -ne 147664410 ]]; then
  echo "ОШИБКА: для Full нужен официальный $silero_dir/v5_6_ru.pt (147664410 байт)." >&2
  exit 3
fi
mkdir -p "$silero_stage"
cp -- "$silero_dir/v5_6_ru.pt" "$silero_stage/"
printf '%s  %s\n' "$silero_sha" "$silero_stage/v5_6_ru.pt" | sha256sum -c -
cp -- packaging/licenses/Silero-CC-BY-NC-SA-4.0.txt "$silero_stage/LICENSE.txt"
cp -- packaging/licenses/Silero-NOTICE.txt "$silero_stage/NOTICE.txt"
if [[ -d artifacts/tts/voices ]]; then cp -R -- artifacts/tts/voices publish/app-inno/models/tts/; fi

# 2.61.0: страхуемся от «протекших» артефактов Qwen в publish — старый
# инкрементальный каталог весов и ort-cuda (~277 МБ, нужны только CUDA-сессии
# Qwen) не должны попасть в установку. В .iss они и так исключены из свипа
# (Excludes: ort-cuda\*, Source на qwen3-tts-* убран), rm здесь — дешёвая
# защита от мусора в SHA256SUMS и лишних байтов паблиша.
rm -rf publish/app-inno/models/tts/qwen3-tts-0.6b-onnx \
       publish/app-inno/ort-cuda

# Малый автономный помощник для PrepareToInstall. Использует системный .NET
# Framework 4.x; ни установленный Buddy, ни dotnet в PATH пользователя не нужны.
CSC="$(cygpath -u "${WINDIR:-${SystemRoot:-C:/Windows}}")/Microsoft.NET/Framework64/v4.0.30319/csc.exe"
mkdir -p publish/setup-tools
MSYS_NO_PATHCONV=1 "$CSC" /nologo /optimize+ /warnaserror+ /platform:x64 /target:exe \
  "/out:$(cygpath -aw publish/setup-tools/BBProfileReset.exe)" "$(cygpath -aw packaging/inno/ProfileReset.cs)"

echo "[3/4] Компиляция Full (+ Whisper)…"
MSYS_NO_PATHCONV=1 "$ISCC" "/O$OUT_WIN" packaging/inno/BrainstormBuddy.iss
FULL_EXE="$OUT_DIR/BrainstormBuddy-Setup-Full.exe"
[[ -s "$FULL_EXE" ]] || { echo "ОШИБКА: ISCC не создал $FULL_EXE." >&2; exit 5; }
echo "[4/4] SHA256SUMS (Full, модели, руководства)…"
SUMFILES=(
  "$FULL_EXE"
  publish/app-inno/LICENSE
  publish/app-inno/THIRD-PARTY-NOTICES.txt
  "$silero_stage/v5_6_ru.pt" "$silero_stage/LICENSE.txt" "$silero_stage/NOTICE.txt"
  publish/app-inno/models/*.*
  publish/app-inno/nemo-speech/*
  publish/app-inno/tessdata/*
)
for doc in "$DOCS"/* "$MANUALS"/*; do
  if [[ -f "$doc" ]]; then SUMFILES+=("$doc"); fi
done
if [ -d publish/app-inno/models/e5 ]; then
  SUMFILES+=(publish/app-inno/models/e5/*)
fi
sha256sum -b "${SUMFILES[@]}" | tr -d '\r' > "$OUT_DIR/SHA256SUMS.txt.tmp"
mv -f -- "$OUT_DIR/SHA256SUMS.txt.tmp" "$OUT_DIR/SHA256SUMS.txt"
echo "      $OUT_DIR/SHA256SUMS.txt:"
sed 's/^/        /' "$OUT_DIR"/SHA256SUMS.txt
ls -l -- "$FULL_EXE"
