"""Prepare pinned upstream code/assets and apply the Shuangpin Link overlay."""

import argparse
import hashlib
import json
import re
import runpy
import shutil
import subprocess
import time
import urllib.request
from pathlib import Path, PurePosixPath
from zipfile import ZipFile


ROOT = Path(__file__).resolve().parents[1]
BUILD = ROOT / ".build"
VENDOR = BUILD / "vendor"
TRIME_TAG = "v3.3.13"
TRIME_REV = "b5cad1a49095a3652e9188982de400ca3a653f37"
ICE_REV = "927e1cf1d3eeb9bf4be85e3f684dba4dd485b6f6"
ARCHES = ("arm64-v8a", "x86_64")
INPUT_SCHEMES = ("double_pinyin_mspy", "rime_ice")
SCHEMA_DEPENDENCIES = ("melt_eng", "radical_pinyin")
PACKAGED_SCHEMAS = {f"{name}.schema.yaml" for name in (*INPUT_SCHEMES, *SCHEMA_DEPENDENCIES)}
CHECKSUMS = {
    "predict.db": "2a5a2b7c77f8f3d7c0836dfc8fd8b791ac2574d8bd93a3a2baaae1ee4861f5be",
    "trime-arm64.apk": "e7535ea421a25962eb2ea37c46ff867838e69d33ba6d935876ab84d108de5020",
    "trime-x86_64.apk": "d3bfbc84a99d77e150e9918ddb9d1a348a730bdbbbea5c0c1ee4375356a6f221",
}


def run(*args, cwd=ROOT):
    return subprocess.check_output(args, cwd=cwd, text=True).strip()


def checkout(name, url, ref, commit):
    path = BUILD / name
    cmd = ["git", "-c", "http.proxy=", "-c", f"safe.directory={path.as_posix()}"]
    if not (path / ".git").exists():
        subprocess.run([*cmd, "init", str(path)], check=True, cwd=ROOT)
        subprocess.run([*cmd, "-C", str(path), "fetch", "--depth", "1", url, ref], check=True)
        subprocess.run([*cmd, "-C", str(path), "checkout", "--detach", "FETCH_HEAD"], check=True)
    actual = run(*cmd, "-C", str(path), "rev-parse", "HEAD")
    if actual != commit:
        raise RuntimeError(f"Unexpected {name} revision: {actual}")
    return path


def download(name, url):
    VENDOR.mkdir(parents=True, exist_ok=True)
    target = VENDOR / name
    if target.is_file() and target.stat().st_size:
        if hashlib.sha256(target.read_bytes()).hexdigest() != CHECKSUMS[name]:
            raise RuntimeError(f"Cached asset checksum mismatch: {target}")
        return target
    for attempt in range(3):
        try:
            request = urllib.request.Request(url, headers={"User-Agent": "ShuangpinLink-build/1"})
            with urllib.request.urlopen(request, timeout=60) as response, target.with_suffix(".part").open("wb") as output:
                shutil.copyfileobj(response, output)
            if hashlib.sha256(target.with_suffix(".part").read_bytes()).hexdigest() != CHECKSUMS[name]:
                raise RuntimeError(f"Downloaded asset checksum mismatch: {name}")
            target.with_suffix(".part").replace(target)
            return target
        except OSError:
            if attempt == 2:
                raise
            time.sleep(2 ** attempt)


def write_initials_index(source, destination, phrases):
    # A small index makes common initialisms visible even when MSPY reads the same keys
    # as an exact syllable. The spelling algebra handles mixed and less common readings.
    choices = {}
    with source.open(encoding="utf-8") as entries:
        for line in entries:
            fields = line.rstrip().split("\t")
            if len(fields) != 3 or not fields[2].isdigit():
                continue
            word, reading, weight = fields
            syllables = reading.split()
            if not 2 <= len(syllables) <= 8 or not re.fullmatch(r"[\u3400-\u9fff]+", word):
                continue
            score = int(weight)
            if score < (1000 if len(syllables) == 2 else 8000):
                continue
            code = "".join(s[0] for s in syllables)
            if not re.fullmatch("[a-z]+", code):
                continue
            top = choices.setdefault(code, [])
            top.append((score, word))
            top.sort(reverse=True)
            del top[3:]
    # Keep the existing order for common readings; a curated phrase can fill a
    # fourth place even when the same initials occur in three frequent words.
    extra = {}
    for line in phrases.read_text(encoding="utf-8").splitlines():
        if not line or line.startswith("#") or "\t" not in line:
            continue
        word, reading, weight = line.split("\t")
        syllables = reading.split()
        if (not re.fullmatch(r"[\u3400-\u9fff]{3,12}", word) or len(syllables) != len(word)
                or not all(re.fullmatch("[a-z]+", s) for s in syllables) or not weight.isdigit()):
            raise ValueError(f"Invalid curated phrase: {line}")
        code = "".join(s[0] for s in syllables)
        extra.setdefault(code, []).append((int(weight), word))
    for code, additions in extra.items():
        top = choices.setdefault(code, [])
        existing = {word for _, word in top}
        top.extend(item for item in sorted(additions, reverse=True) if item[1] not in existing)
        del top[4:]
    lines = [f'  ["{key}"] = "{" ".join(w for _, w in top)}",' for key, top in sorted(choices.items())]
    destination.write_text("return {\n" + "\n".join(lines) + "\n}\n", encoding="utf-8")


def copy_rime(destination, windows=False):
    src = checkout("rime-ice", "https://github.com/iDvel/rime-ice.git", ICE_REV, ICE_REV)
    destination.mkdir(parents=True, exist_ok=True)
    included = ("lua", "cn_dicts", "en_dicts", "opencc")
    for name in included:
        shutil.copytree(src / name, destination / name, dirs_exist_ok=True)
    # APK extraction and an older preparation can leave starter schemas in this generated tree.
    for path in destination.glob("*.schema.yaml"):
        if path.name not in PACKAGED_SCHEMAS:
            path.unlink()
    for path in src.glob("*.yaml"):
        if path.name.endswith(".schema.yaml") and path.name not in PACKAGED_SCHEMAS:
            continue
        shutil.copyfile(path, destination / path.name)
    (destination / "NOTICE-rime-ice.txt").write_text(
        f"Rime Ice, GPL-3.0-only\nhttps://github.com/iDvel/rime-ice/tree/{ICE_REV}\n", encoding="utf-8"
    )
    shutil.copyfile(src / "LICENSE", destination / "LICENSE-rime-ice.txt")
    if (src / "AUTHORS").exists():
        shutil.copyfile(src / "AUTHORS", destination / "AUTHORS-rime-ice.txt")
    default_yaml = destination / "default.yaml"
    text = default_yaml.read_text(encoding="utf-8")
    scheme_list = "schema_list:\n" + "".join(f"  - schema: {item}\n" for item in INPUT_SCHEMES)
    text, count = re.subn(r"(?ms)^schema_list:\n.*?(?=^[a-z]\w*:)", scheme_list + "\n", text, count=1)
    if count != 1:
        raise RuntimeError("Rime Ice schema list moved")
    text = re.sub(r"(?m)^    - traditionalization[ \t]*(?:#.*)?\n", "", text)
    text = re.sub(r"(?m)^(  page_size: )5\b", r"\g<1>7", text, count=1)
    default_yaml.write_text(text, encoding="utf-8")
    spelling_sets = []
    han_profiles = {}
    for schema_id in INPUT_SCHEMES:
        schema = destination / f"{schema_id}.schema.yaml"
        text = schema.read_text(encoding="utf-8")
        if schema_id == "rime_ice":
            text = text.replace("  name: 雾凇拼音\n", "  name: 普通拼音\n", 1)
        text = re.sub(r"(?m)^  - name: traditionalization[^\n]*\n    states:[^\n]*\n", "", text)
        text = text.replace("switches:\n", "switches:\n  - name: simplification\n    reset: 1\n"
                            "  - name: prediction\n    states: [联想关, 联想开]\n    reset: 1\n", 1)
        text = text.replace("  processors:\n", "  processors:\n    - lua_processor@*link_keys\n    - predictor\n", 1)
        text = text.replace("  segmentors:\n", "  segmentors:\n    - lua_segmentor@*link_segments\n", 1)
        text = text.replace("  translators:\n", "  translators:\n    - lua_translator@*link_completions\n    - predict_translator\n", 1)
        text = re.sub(r"(?m)^    - simplifier@traditionalize[^\n]*\n", "", text)
        text = re.sub(r"(?m)^    - uniquifier",
                      "    - lua_filter@*link_initials\n    - simplifier@link_simplified\n    - lua_filter@*link_words\n    - uniquifier", text, count=1)
        text = text.replace("    - uniquifier",
                            "    - lua_filter@*link_han\n    - lua_filter@*link_shortcuts\n    - uniquifier", 1)
        algebra = re.search(r"(?m)^  algebra:\n(?P<rules>(?:[ \t]+[^\n]*\n|#[^\n]*\n|\n)*)", text)
        if not algebra:
            raise RuntimeError(f"Missing spelling rules in {schema_id}")
        exact = [line.strip().removeprefix("- ") for line in algebra["rules"].splitlines()
                 if line.lstrip().startswith("- ")]
        if schema_id == "double_pinyin_mspy":
            # Keep ordinary pinyin initials (zhong -> z) as well as the MSPY onset key (zhong -> v).
            exact.insert(1, "abbrev/^([a-z]).+$/$1/")
            exact.append("abbrev/^([a-z]).+$/$1/")
        # Preserve order and native Rime penalties. The new alternatives are evaluated on full syllables.
        fuzzy = ["fuzz/eng$/en/", "fuzz/en$/eng/", "fuzz/ing$/in/", "fuzz/in$/ing/"]
        for name, rules in (("exact", exact), ("fuzzy", fuzzy + exact)):
            values = [rule.split(" #", 1)[0].strip() for rule in rules]
            han_profiles[f"{schema_id}_{name}"] = values
            spelling_sets.append(f"{schema_id}_{name}:\n" + "".join(f"  - {json.dumps(rule, ensure_ascii=False)}\n" for rule in values))
        text = text[:algebra.start()] + f"  algebra:\n    __include: link_profile:/{schema_id}\n\n" + text[algebra.end():]
        text += ("\n\npredictor:\n  db: predict.db\n  max_candidates: 12\n  max_iterations: 2\n"
                 "\nlink_simplified:\n  option_name: simplification\n  opencc_config: t2s.json\n  tips: none\n")
        schema.write_text(text, encoding="utf-8")
    (destination / "link_spellings.yaml").write_text("\n".join(spelling_sets), encoding="utf-8")
    shutil.copyfile(ROOT / "rime/link_profile.yaml", destination / "link_profile.yaml")
    for script in (ROOT / "rime").glob("link_*.lua"):
        shutil.copyfile(script, destination / "lua" / script.name)
    phrases = ROOT / "rime/link_phrases.dict.yaml"
    shutil.copyfile(phrases, destination / "cn_dicts" / phrases.name)
    dictionary = destination / "rime_ice.dict.yaml"
    contents = dictionary.read_text(encoding="utf-8")
    # Appending the table preserves native weights for words already in Rime Ice.
    contents, count = re.subn(r"(?m)^  - cn_dicts/others\b[^\n]*$", r"\g<0>\n  - cn_dicts/link_phrases",
                              contents, count=1)
    if count != 1:
        raise RuntimeError("Rime Ice import tables changed")
    dictionary.write_text(contents, encoding="utf-8")
    write_initials_index(src / "cn_dicts/base.dict.yaml", destination / "lua/link_initials_data.lua", phrases)
    dictionaries = destination / "cn_dicts"
    runpy.run_path(str(ROOT / "scripts/build_continuations.py"))["build_continuations"](
        (dictionaries / "base.dict.yaml", dictionaries / "link_phrases.dict.yaml"),
        ROOT / "rime/public_continuations.tsv", destination / "lua/link_public_words_data.lua",
    )
    runpy.run_path(str(ROOT / "scripts/build_mobile_han.py"))["build"](
        dictionaries / "8105.dict.yaml", han_profiles, destination / "lua/link_han_data.lua",
    )
    if not windows:
        shutil.copyfile(ROOT / "rime/english_corrections.tsv", destination / "english_corrections.tsv")
    shutil.copyfile(download("predict.db", "https://github.com/rime/librime-predict/releases/download/data-1.0/predict.db"),
                    destination / "predict.db")
    if windows:
        (destination / "weasel.custom.yaml").unlink(missing_ok=True)
        for name in ("default.custom.yaml", "shuangpin_link.custom.yaml"):
            shutil.copyfile(ROOT / "rime" / name, destination / name)


def extract_apk(file, native, assets, arch):
    with ZipFile(file) as apk:
        files = apk.namelist()
        for name in files:
            if name.startswith(f"lib/{arch}/") and name.endswith(".so"):
                base = PurePosixPath(name).name
                target = native / arch / base
            elif name.startswith("assets/shared/") and not name.endswith("/"):
                parts = PurePosixPath(name).parts[2:]
                if any(part in ("..", ".") for part in parts):
                    raise ValueError("Invalid asset path")
                target = assets.joinpath(*parts)
            else:
                continue
            if target.is_symlink():
                target.unlink()
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(apk.read(name))
        if not list((native / arch).glob("*rime*.so")):
            raise RuntimeError(f"Missing Rime JNI binaries: {arch}")


def change(file, edits):
    text = file.read_text(encoding="utf-8")
    for before, after in edits:
        if after in text:
            continue
        if text.count(before) != 1:
            raise RuntimeError(f"Upstream layout changed: {file.name}, {before[:75]}")
        text = text.replace(before, after, 1)
    file.write_text(text, encoding="utf-8")


def restrict_android_schemes(java):
    manager = java / "core/data/UserDataManager.kt"
    text = manager.read_text(encoding="utf-8")
    if "val inputSchemeIds" not in text:
        ids = ", ".join(f'"{item}"' for item in INPUT_SCHEMES)
        text, count = re.subn(
            r'(?ms)^    private const val SCHEMA_LIST_CUSTOM_PATCH = """.*?^    """\n',
            f"    val inputSchemeIds = listOf({ids})\n", text, count=1,
        )
        if count != 1:
            raise RuntimeError("Trime's first-run schema configuration moved")
        manager.write_text(text, encoding="utf-8")
    change(manager, [
        ('''    fun ensureDefaultCustomConfig() {
        val custom = File(userDataDir, DEFAULT_CUSTOM_FILE_NAME)
        if (!custom.exists() && custom.createNewFile()) {
            custom.writeText(SCHEMA_LIST_CUSTOM_PATCH.trimIndent())
        }
    }''', r'''    fun ensureDefaultCustomConfig(): Boolean {
        val custom = File(userDataDir, DEFAULT_CUSTOM_FILE_NAME)
        val original = if (custom.isFile) custom.readText().replace("\r\n", "\n") else ""
        val entry = Regex("""(?m)^([ \t]+)schema_list[ \t]*:[^\n]*(?:\n(?:\1[ \t]+|\1(?=-))[^\n]*)*""").find(original)
        val patchHeader = Regex("""(?m)^patch[ \t]*:[ \t]*(?:\{[ \t]*\})?[ \t]*(?:#[^\n]*)?$""").find(original)
        fun schemaList(indent: String): String = buildString {
            append(indent).append("schema_list:")
            for (id in inputSchemeIds) append('\n').append(indent).append("  - schema: ").append(id)
        }
        val updated = when {
            entry != null -> original.replaceRange(entry.range, schemaList(entry.groupValues[1]))
            patchHeader != null -> {
                val indent = Regex("""(?m)^([ \t]+)\S""").find(original, patchHeader.range.last + 1)
                    ?.groupValues?.get(1) ?: "  "
                original.replaceRange(patchHeader.range, "patch:\n${schemaList(indent)}")
            }
            // Existing flow-style patch maps are left intact. The keyboard picker still uses the supported IDs.
            Regex("""(?m)^patch[ \t]*:""").containsMatchIn(original) -> return false
            original.isBlank() -> "patch:\n${schemaList("  ")}\n"
            else -> "${original.trimEnd()}\n\npatch:\n${schemaList("  ")}\n"
        }
        if (updated == original) return false
        custom.parentFile?.mkdirs()
        val atomic = AtomicFile(custom)
        val out = atomic.startWrite()
        try {
            out.write(updated.toByteArray(Charsets.UTF_8))
            atomic.finishWrite(out)
        } catch (error: IOException) {
            atomic.failWrite(out)
            throw error
        }
        return true
    }'''),
    ])
    rime = java / "core/Rime.kt"
    change(rime, [
        ('    override suspend fun availableSchemata(): Array<SchemaItem> = withRimeContext { getAvailableRimeSchemaList() }',
         '''    private fun Array<SchemaItem>.supportedSchemata(): Array<SchemaItem> = UserDataManager.inputSchemeIds
        .mapNotNull { id -> firstOrNull { it.id == id } }
        .toTypedArray()

    override suspend fun availableSchemata(): Array<SchemaItem> = withRimeContext { getAvailableRimeSchemaList().supportedSchemata() }'''),
        ('    override suspend fun enabledSchemata(): Array<SchemaItem> = withRimeContext { getSelectedRimeSchemaList() }',
         '    override suspend fun enabledSchemata(): Array<SchemaItem> = withRimeContext { getSelectedRimeSchemaList().supportedSchemata() }'),
        ('    override suspend fun setEnabledSchemata(schemaIds: Array<String>) = withRimeContext { selectRimeSchemas(schemaIds) }',
         '    override suspend fun setEnabledSchemata(schemaIds: Array<String>) = withRimeContext { selectRimeSchemas(UserDataManager.inputSchemeIds.toTypedArray()) }'),
        ('    override suspend fun selectedSchemata(): Array<SchemaItem> = withRimeContext { getRimeSchemaList() }',
         '    override suspend fun selectedSchemata(): Array<SchemaItem> = withRimeContext { getRimeSchemaList().supportedSchemata() }'),
        ('    override suspend fun selectSchema(schemaId: String) = withRimeContext { selectRimeSchema(schemaId) }',
         '    override suspend fun selectSchema(schemaId: String) = withRimeContext { schemaId in UserDataManager.inputSchemeIds && selectRimeSchema(schemaId) }'),
        ('        UserDataManager.ensureDefaultCustomConfig()',
         '        val schemaConfigChanged = UserDataManager.ensureDefaultCustomConfig()'),
        ('            fullCheck,\n        )', '            fullCheck || schemaConfigChanged,\n        )'),
    ])
    picker = java / "ime/dialog/EnabledSchemaPickerDialog.kt"
    change(picker, [
        ('                setTitle(R.string.select_current_schema)', '                setTitle("输入方案")'),
    ])
    for filename, api in (("ime/keyboard/CommonKeyboardActionListener.kt", "api"),
                          ("ime/switches/SwitchOptionWindow.kt", "r")):
        path = java / filename
        text = path.read_text(encoding="utf-8")
        call = f"EnabledSchemaPickerDialog.build({api}, service.lifecycleScope, context)"
        text = re.sub(
            re.escape(call) + r" \{\n +setNegativeButton\(R\.string\.enable_schemata\) \{ _, _ ->\n +AppUtils\.launchMainToSchemaList\(context\)\n +\}\n +\}",
            call, text, count=1,
        )
        path.write_text(text, encoding="utf-8")


def prepare_android():
    src = checkout("trime", "https://github.com/osfans/trime.git", f"refs/tags/{TRIME_TAG}", TRIME_REV)
    app = src / "app"
    assets = app / "src/main/assets/shared"
    java = app / "src/main/java/com/osfans/trime"
    for arch, name in zip(ARCHES, ("trime-arm64.apk", "trime-x86_64.apk"), strict=True):
        apk = download(name, f"https://github.com/osfans/trime/releases/download/{TRIME_TAG}/com.osfans.trime-v3.3.13-0-gb5cad1a4-{arch}-release.apk")
        extract_apk(apk, app / "prebuilt", assets, arch)
    copy_rime(assets)
    shutil.copytree(ROOT / "android/overlay", java / "link", dirs_exist_ok=True)
    shutil.copyfile(ROOT / "android/res/xml/link_update_paths.xml", app / "src/main/res/xml/link_update_paths.xml")
    release = ROOT / "updates"
    update_assets = assets.parent / "ime-update"
    update_assets.mkdir(parents=True, exist_ok=True)
    shutil.copyfile(release / "public-key.spki.b64", update_assets / "public-key.spki.b64")
    shutil.copyfile(release / "version.json", update_assets / "version.json")
    version = json.loads((release / "version.json").read_text(encoding="utf-8"))
    version_code, version_name = version["versionCode"], version["versionName"]
    if type(version_code) is not int or not 1 <= version_code <= 2_100_000_000:
        raise ValueError("Invalid Android update version code")
    if not isinstance(version_name, str) or not re.fullmatch(r"[0-9A-Za-z][0-9A-Za-z.+-]{0,63}", version_name):
        raise ValueError("Invalid Android update version name")
    gradle = app / "build.gradle.kts"
    old_plugin = '    id("com.osfans.trime.opencc-data")\n'
    text = gradle.read_text(encoding="utf-8")
    text = text.replace(old_plugin, "", 1)
    for field, before, after in (("versionCode", r"[0-9]+", str(version_code)),
                                 ("versionName", r'"[^"\r\n]*"', f'"{version_name}"')):
        text, count = re.subn(rf"(?m)^        {field} = {before}$", f"        {field} = {after}", text)
        if count != 1:
            raise RuntimeError(f"Upstream layout changed: {gradle.name}, {field}")
    gradle.write_text(text, encoding="utf-8")
    change(gradle, [
        ('applicationId = "com.osfans.trime"', 'applicationId = "io.github.winner798.shuangpinlink"'),
        ("minSdk = 21", "minSdk = 29"),
        ("dependencies {\n    ksp", 'dependencies {\n    implementation("com.journeyapps:zxing-android-embedded:4.3.0")\n    ksp'),
        ('resValue("string", "trime_app_name", "@string/app_name_release")', 'resValue("string", "trime_app_name", "双拼互联")'),
        ('resValue("string", "trime_app_name", "@string/app_name_debug")', 'resValue("string", "trime_app_name", "双拼互联（测试）")'),
    ])
    change(app / "src/main/AndroidManifest.xml", [
        ('    <uses-permission android:name="android.permission.VIBRATE" />',
         '    <uses-permission android:name="android.permission.INTERNET" />\n    <uses-permission android:name="android.permission.VIBRATE" />'),
        ('    <uses-permission android:name="android.permission.POST_NOTIFICATIONS" />',
         '    <uses-permission android:name="android.permission.POST_NOTIFICATIONS" />\n'
         '    <uses-permission android:name="android.permission.REQUEST_INSTALL_PACKAGES" />'),
        ('android:allowBackup="true"', 'android:allowBackup="false"\n        android:usesCleartextTraffic="false"'),
        ('        <!-- Settings activity -->', '        <activity android:name=".link.LinkActivity" android:exported="false" />\n\n        <!-- Settings activity -->'),
        ('        <activity android:name=".link.LinkActivity" android:exported="false" />',
         '        <provider\n'
         '            android:name=".link.LinkUpdateFileProvider"\n'
         '            android:authorities="${applicationId}.link-updates"\n'
         '            android:exported="false"\n'
         '            android:grantUriPermissions="true">\n'
         '            <meta-data\n'
         '                android:name="android.support.FILE_PROVIDER_PATHS"\n'
         '                android:resource="@xml/link_update_paths" />\n'
         '        </provider>\n\n'
         '        <activity android:name=".link.LinkActivity" android:exported="false" />'),
    ])
    restrict_android_schemes(java)
    change(java / "core/data/UserDataManager.kt", [
        ('            val allPaths = (localMap.keys + remoteMap.keys + oldManifest.files.keys)',
         '            val allPaths = (localMap.keys + remoteMap.keys + oldManifest.files.keys)\n'
         '                .filterNot { it == "link_habits" || it.startsWith("link_habits/") }'),
    ])
    change(java / "core/Rime.kt", [
        ("        val schemaConfigChanged = UserDataManager.ensureDefaultCustomConfig()",
         '        java.io.File(UserDataManager.userDataDir, "link_habits").mkdirs()\n'
         '        val schemaConfigChanged = UserDataManager.ensureDefaultCustomConfig()'),
    ])
    change(java / "core/RimeApi.kt", [
        ("    suspend fun syncUserData(): Boolean", "    suspend fun clearLinkedDictionary()\n    suspend fun syncUserData(): Boolean"),
    ])
    rime_file = java / "core/Rime.kt"
    if "override suspend fun clearLinkedDictionary()" not in rime_file.read_text(encoding="utf-8"):
        change(rime_file, [
        ("    override suspend fun syncUserData(): Boolean = lock.withLock {",
         """    override suspend fun clearLinkedDictionary(): Unit = lock.withLock {
        withRimeContext {
            exitRime()
            try {
                val user = UserDataManager.userDataDir
                val database = java.io.File(user, "rime_ice.userdb")
                check(!database.exists() || database.deleteRecursively())
                val sync = java.io.File(user, "sync")
                for (folder in sync.listFiles().orEmpty().filter { it.isDirectory }) {
                    val snapshot = java.io.File(folder, "rime_ice.userdb.txt")
                    check(!snapshot.exists() || snapshot.delete())
                }
            } finally {
                startRime(false)
            }
        }
    }

    override suspend fun syncUserData(): Boolean = lock.withLock {"""),
        ])
    change(rime_file, [
        ('                val database = java.io.File(user, "rime_ice.userdb")',
         '                val habits = java.io.File(user, "link_habits")\n'
         '                check(!habits.exists() || habits.deleteRecursively())\n'
         '                val database = java.io.File(user, "rime_ice.userdb")'),
    ])
    service = java / "ime/core/TrimeInputMethodService.kt"
    change(service, [
        ("    private lateinit var rime: RimeSession", "    private lateinit var rime: RimeSession\n    private lateinit var clipboardLink: com.osfans.trime.link.ClipboardLink"),
        ("        super.onCreate()", "        super.onCreate()\n        clipboardLink = com.osfans.trime.link.ClipboardLink(this, lifecycleScope, rime)\n        clipboardLink.start()"),
        ("        super.onDestroy()", "        clipboardLink.close()\n        super.onDestroy()"),
        ('        Timber.d("onStartInput: restarting=$restarting")',
         '        Timber.d("onStartInput: restarting=$restarting")\n        clipboardLink.editor(attribute)'),
        ('        Timber.d("onStartInputView: restarting=$restarting")',
         '        Timber.d("onStartInputView: restarting=$restarting")\n        clipboardLink.resume(attribute)'),
    ])
    change(java / "ui/main/settings/ProfileSettingsFragment.kt", [
        ("            addCategory(R.string.storage)",
         "            addPreference(Preference(ctx).apply {\n"
         '                title = "双拼互联 · 剪贴板和词库"\n'
         "                isIconSpaceReserved = false\n"
         "                intent = android.content.Intent(ctx, com.osfans.trime.link.LinkActivity::class.java)\n"
         "            })\n"
         "            addCategory(R.string.storage)"),
    ])
    keyboard = java / "ime/keyboard/KeyboardWindow.kt"
    # The engine owns the temporary ASCII override. Views can be created or hidden
    # independently of editor focus, notably for TYPE_NULL fields in settings.
    keyboard_source = keyboard.read_text(encoding="utf-8")
    start = keyboard_source.index("    override fun onStartInput(info: EditorInfo) {")
    end = keyboard_source.index("    private fun dispatchCapsState(", start)
    keyboard_source = keyboard_source[:start] + '''    override fun onStartInput(info: EditorInfo) {
        switchKeyboard(com.osfans.trime.link.LinkInputOptions.keyboardForEditor(info), applyLayoutMode = false)
    }

''' + keyboard_source[end:]
    keyboard.write_text(keyboard_source.replace("    private var tempAsciiMode: Boolean? = null\n", ""), encoding="utf-8")
    change(keyboard, [
        ("fun switchKeyboard(to: String) {", "fun switchKeyboard(to: String, applyLayoutMode: Boolean = true) {"),
        ("private fun attachKeyboard(target: String) {", "private fun attachKeyboard(target: String, applyLayoutMode: Boolean = true) {"),
        ("private fun detachCurrentView() {", "private fun detachCurrentView(saveMode: Boolean = true) {"),
        ("        activeKeyboard?.lastAsciiMode = rime.run { statusCached }.isAsciiMode",
         "        if (saveMode) activeKeyboard?.lastAsciiMode = rime.run { statusCached }.isAsciiMode"),
        ('        attachKeyboard(evalKeyboard(".default"))', '        attachKeyboard(evalKeyboard(".default"), applyLayoutMode = false)'),
        ("            detachCurrentView()\n            attachKeyboard(target)",
         "            detachCurrentView(saveMode = applyLayoutMode)\n            attachKeyboard(target, applyLayoutMode)"),
        ("        detachCurrentView()\n        if (isAll)", "        detachCurrentView(saveMode = false)\n        if (isAll)"),
        ("        attachKeyboard(id)\n    }", "        attachKeyboard(id, applyLayoutMode = false)\n    }"),
    ])
    layout_start = "            val currentMode = rime.run { statusCached }.isAsciiMode"
    layout_end = "            currentKeyboard = it"
    text = keyboard.read_text(encoding="utf-8")
    if layout_start in text:
        begin = text.index(layout_start)
        end = text.index(layout_end, begin)
        keyboard.write_text(text[:begin] + '''            if (applyLayoutMode) {
                val targetMode = if (it.resetAsciiMode) it.asciiMode else it.lastAsciiMode
                service.postRimeJob {
                    setRuntimeOption(if (target == "number") "link_number_layout" else "link_other_layout", targetMode)
                }
            }

''' + text[end:], encoding="utf-8")
    runpy.run_path(str(ROOT / "android/apply_design.py"))["apply_design"](src, assets)
    change(service, [
        ("            setNullInputType(isNullType)", '''            val privateField = isNullType || com.osfans.trime.link.sensitiveEditor(attribute)
            setRuntimeOption("link_private", privateField)
            setRuntimeOption("incognito_mode", privateField)
            setRuntimeOption("link_new_editor", !getRuntimeOption("link_new_editor"))
            setNullInputType(isNullType)'''),
    ])
    change(service, [
        ('            val privateField = isNullType || com.osfans.trime.link.sensitiveEditor(attribute)',
         '            setRuntimeOption("link_editor_ascii", com.osfans.trime.link.LinkInputOptions.keyboardForEditor(attribute).isNotEmpty())\n'
         '            val privateField = isNullType || com.osfans.trime.link.sensitiveEditor(attribute)'),
    ])
    rime = java / "core/Rime.kt"
    code = rime.read_text(encoding="utf-8")
    start = code.index("): Unit = withRimeContext {", code.index("    override suspend fun setRuntimeOption("))
    body = code.index("\n", start) + 1
    end = code.index("\n    }", body)
    code = code[:body] + '''        when (option) {
            "link_editor_ascii" -> {
                deferredNumberAscii = false
                editorMode.enter(value, getRimeOption("ascii_mode"))?.let { setRimeOption("ascii_mode", it) }
            }
            "link_new_editor" -> {
                if (!getRimeOption("link_private")) {
                    com.osfans.trime.link.LinkShortcuts.attach(getRimeOption("link_shortcuts_loaded")) {
                        setRimeOption("link_reload_shortcuts", !getRimeOption("link_reload_shortcuts"))
                        setRimeOption("link_shortcuts_loaded", true)
                    }
                }
                setRimeOption(option, value)
            }
            "link_user_ascii" -> {
                deferredNumberAscii = false
                setRimeOption("ascii_mode", editorMode.select(value))
            }
            "link_private" -> {
                if (!getRimeOption("link_vault_ready") && !value) {
                    com.osfans.trime.link.HabitVault.attach(UserDataManager.userDataDir) {
                        setRimeOption("link_unlock", !getRimeOption("link_unlock"))
                        getRimeOption("link_vault_ready")
                    }
                }
                deferredNumberAscii = false
                editorMode.privateField = value
                setRimeOption(option, value)
                applyEditorLanguage()
            }
            "ascii_mode" -> setRimeOption(option, editorMode.layout(value))
            "link_number_layout", "link_other_layout" -> {
                val current = getRimeOption("ascii_mode")
                deferredNumberAscii = option == "link_number_layout" && value && !current &&
                    identifierPrefix.matches(getRimeRawInput())
                if (!deferredNumberAscii && current != value) {
                    if (commitRimeComposition()) emitResponse()
                    setRimeOption("ascii_mode", editorMode.layout(value))
                }
            }
            else -> setRimeOption(option, value)
        }''' + code[end:]
    # Replace this bounded section so both pristine and previously prepared checkouts converge.
    key_start = code.index("    private fun processKeyInner(")
    start = min((code.index(marker) for marker in ("    private var asciiBeforeField:", "    private var linkPrivateEditor", "    private val editorMode =")
                 if marker in code), default=key_start)
    end = code.index("        lastAsciiTipsText = asciiTipsText(getRimeStatus())", key_start)
    code = code[:start] + '''    private val editorMode = com.osfans.trime.link.LinkEditorMode()
    private var deferredNumberAscii = false
    private val identifierPrefix = Regex("[A-Z][A-Za-z0-9]*")

    private fun applyEditorLanguage() {
        val needed = editorMode.required() ?: return
        if (getRimeOption("ascii_mode") != needed) setRimeOption("ascii_mode", needed)
    }

    private fun processKeyInner(value: Int, modifiers: Int, isVirtual: Boolean): Boolean {
        if (deferredNumberAscii && getRimeRawInput().isEmpty()) {
            deferredNumberAscii = false
            setRimeOption("ascii_mode", editorMode.layout(true))
        }
        applyEditorLanguage()
''' + code[end:]
    code = code.replace("        protectPrivateEditor()", "        applyEditorLanguage()")
    rime.write_text(code, encoding="utf-8")
    change(rime, [
        ("        val handled = processRimeKey(value, modifiers)\n        emitResponse()", '''        val hardwareShift = !isVirtual && (value == 0xffe1 || value == 0xffe2)
        val before = if (hardwareShift) getRimeOption("ascii_mode") else false
        val handled = processRimeKey(value, modifiers)
        if (hardwareShift) {
            val after = getRimeOption("ascii_mode")
            if (before != after) editorMode.select(after)
        }
        applyEditorLanguage()
        emitResponse()'''),
        ("        clearRimeComposition()\n        emitResponse()", "        clearRimeComposition()\n        applyEditorLanguage()\n        emitResponse()"),
        ('    override suspend fun simulateKeySequence(sequence: String): Boolean = withRimeContext {\n'
         '        Timber.d("simulateKeySequence: $sequence")',
         '    override suspend fun simulateKeySequence(sequence: String): Boolean = withRimeContext {\n'
         '        applyEditorLanguage()'),
    ])
    actions = java / "ime/keyboard/CommonKeyboardActionListener.kt"
    code = actions.read_text(encoding="utf-8")
    start = code.index("            private fun handleSwitchCharset(action: KeyAction) {")
    end = code.index("            private fun handleLanguageSwitch(", start)
    actions.write_text(code[:start] + '''            private fun handleSwitchCharset(action: KeyAction) {
                val option = action.toggle.ifEmpty { return }
                service.postRimeJob {
                    if (option == "ascii_mode" && getRuntimeOption("link_private")) return@postRimeJob
                    val next = !getRuntimeOption(option)
                    val raw = if (option == "ascii_mode" && statusCached.isComposing) getRawInput() else ""
                    setRuntimeOption(if (option == "ascii_mode") "link_user_ascii" else option, next)
                    if (raw.isNotEmpty()) {
                        service.commitText(raw)
                        clearComposition()
                    }
                }
            }

''' + code[end:], encoding="utf-8")


def prepare_windows():
    copy_rime(BUILD / "windows-data", windows=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("target", choices=("android", "windows"))
    BUILD.mkdir(parents=True, exist_ok=True)
    args = parser.parse_args()
    {"android": prepare_android, "windows": prepare_windows}[args.target]()
