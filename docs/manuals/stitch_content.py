"""Load the two user guides from one ordered manifest, without generating Python files.

Each fragment provides chapters(h) -> list[(title, html)]. The administrator
manual has its own entry point and is deliberately not part of this manifest.
Run this file on its own to list missing bilingual sources without starting Word.
"""
from importlib.util import module_from_spec, spec_from_file_location
from pathlib import Path

BASE = Path(__file__).resolve().parent
LANG_DIRS = {"ru": BASE / "_frag", "en": BASE / "_frag_en"}
USER_FRAGS = (
    "a1_start_overlay.py",
    "a2_api_llm.py",
    "a3_audio_stt.py",
    "a4_filetranscription.py",
    "a5_overlay_hotkeys_tray.py",
    "a8_memory.py",
    "a9_mcp.py",
    "a12_mcp_codex.py",
    "a10_images.py",
    "a6_summary_agents_diag.py",
    "a11_backup_search.py",
    "a13_voice.py",
    "a14_tools.py",
    "a15_workspace_services.py",
)


def check_sources(languages):
    missing = [LANG_DIRS[lang] / name for lang in languages for name in USER_FRAGS
               if not (LANG_DIRS[lang] / name).is_file()]
    if missing:
        raise FileNotFoundError("Missing user-guide fragments:\n" + "\n".join(map(str, missing)))


def user_chapters(lang, h):
    chapters = []
    for name in USER_FRAGS:
        path = LANG_DIRS[lang] / name
        spec = spec_from_file_location(f"_bb_{lang}_{path.stem}", path)
        if spec is None or spec.loader is None:
            raise ImportError(f"Cannot load {path}")
        module = module_from_spec(spec)
        spec.loader.exec_module(module)
        section = module.chapters(h)
        if not isinstance(section, list) or not section or not all(
            isinstance(pair, tuple) and len(pair) == 2
            and all(isinstance(text, str) and text.strip() for text in pair)
            for pair in section
        ):
            raise ValueError(f"{path}: expected one or more (chapter title, body) pairs")
        chapters.extend(section)
    return chapters


if __name__ == "__main__":
    check_sources(LANG_DIRS)
    print(f"Both user guides have all {len(USER_FRAGS)} source fragments.")
