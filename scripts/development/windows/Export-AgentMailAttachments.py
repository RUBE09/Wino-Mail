#!/usr/bin/env python3
"""Export named PDF, DOCX, XLSX and CSV attachments from local Agent Mail MIME storage."""

from __future__ import annotations

import argparse
import email.errors
import email.policy
import hashlib
import os
import re
import shutil
import stat
import subprocess
import sys
from email.parser import BytesParser

PACKAGE_PROFILES = {
    "debug": ("Debug", "AgentWork.AgentMail.Debug"),
    "agentmailsideload": ("AgentMailSideload", "AgentWork.AgentMail"),
}
DEFAULT_PACKAGE_PROFILE = "debug"
MAIL_FILE_NAME = "mail.eml"
ALLOWED_EXTENSIONS = frozenset({".pdf", ".docx", ".xlsx", ".csv"})
GUID_RE = re.compile(r"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")
FAMILY_RE = re.compile(r"[A-Za-z0-9._-]+")
INVALID_WINDOWS_CHARS_RE = re.compile(r'[<>:"/\\|?*\x00-\x1f\x7f]')
RESERVED_NAMES = frozenset(
    {"CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$"}
    | {f"COM{i}" for i in range(1, 10)}
    | {f"LPT{i}" for i in range(1, 10)}
    | {f"COM{c}" for c in "¹²³"}
    | {f"LPT{c}" for c in "¹²³"}
)
BASE64_DEFECTS = tuple(
    defect
    for defect in (
        getattr(email.errors, "InvalidBase64PaddingDefect", None),
        getattr(email.errors, "InvalidBase64CharactersDefect", None),
        getattr(email.errors, "InvalidBase64LengthDefect", None),
    )
    if defect is not None
)
MISSING_HEADER_DEFECT = getattr(email.errors, "MissingHeaderBodySeparatorDefect", None)

MAX_EML_BYTES = 64 * 1024 * 1024
MAX_ATTACHMENT_BYTES = 32 * 1024 * 1024
MAX_DEST_SCAN_FILES = 100_000
MAX_NAME_STEM = 80
COPY_CHUNK = 1024 * 1024


class ScriptError(Exception):
    pass


class Stats:
    def __init__(self) -> None:
        self.message_dirs = 0
        self.valid_messages = 0
        self.missing_or_corrupt = 0
        self.subject_matches = 0
        self.document_attachments = 0
        self.skipped_duplicate = 0
        self.skipped_too_large = 0
        self.skipped_link = 0
        self.skipped_write = 0
        self.exportable = 0
        self.exported = 0


class ChineseArgumentParser(argparse.ArgumentParser):
    def format_usage(self) -> str:
        text = super().format_usage()
        if text.startswith("usage: "):
            return "用法: " + text[len("usage: "):]
        return text

    def error(self, message: str) -> None:
        self.print_usage(sys.stderr)
        self.exit(2, f"{self.prog}: 错误: {message}\n")


def is_reparse_stat(st: os.stat_result) -> bool:
    if stat.S_ISLNK(st.st_mode):
        return True
    attrs = getattr(st, "st_file_attributes", 0)
    return bool(attrs & getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0))


def lstat_quiet(path: str) -> os.stat_result | None:
    try:
        return os.lstat(path)
    except OSError:
        return None


def absolute_path(value: str) -> str:
    if not value or not value.strip():
        raise ScriptError("路径不能为空")
    return os.path.abspath(os.path.expandvars(os.path.expanduser(value)))


def assert_safe_existing_chain(path: str, label: str) -> None:
    current = os.path.abspath(path)
    chain: list[str] = []
    while True:
        chain.append(current)
        parent = os.path.dirname(current)
        if not parent or parent == current:
            break
        current = parent
    for item in reversed(chain):
        try:
            st = os.lstat(item)
        except FileNotFoundError:
            continue
        except OSError as exc:
            raise ScriptError(f"无法检查{label}路径") from exc
        if is_reparse_stat(st):
            raise ScriptError(f"{label}路径包含符号链接或目录联接")


def sorted_entries(path: str) -> list[os.DirEntry] | None:
    try:
        with os.scandir(path) as iterator:
            entries = list(iterator)
    except OSError:
        return None
    entries.sort(key=lambda entry: entry.name.casefold())
    return entries


def safe_stat(entry: os.DirEntry) -> os.stat_result | None:
    try:
        return entry.stat(follow_symlinks=False)
    except OSError:
        return None


def is_directory_stat(st: os.stat_result) -> bool:
    return not is_reparse_stat(st) and stat.S_ISDIR(st.st_mode)


def is_guid(name: str) -> bool:
    return GUID_RE.fullmatch(name) is not None


def has_guid_child(path: str) -> bool:
    entries = sorted_entries(path)
    if not entries:
        return False
    return any(is_guid(entry.name) for entry in entries)


def parse_package_profile(value: str) -> str:
    normalized = value.strip().casefold().replace("-", "").replace("_", "")
    if normalized not in PACKAGE_PROFILES:
        raise argparse.ArgumentTypeError("包配置必须是 Debug 或 AgentMailSideload")
    return normalized


def query_package_family(package_name: str) -> str | None:
    if os.name != "nt":
        return None
    executable = shutil.which("powershell.exe") or shutil.which("pwsh")
    if not executable:
        return None
    command = (
        "$ErrorActionPreference = 'Stop'; "
        f"$name = '{package_name}'; "
        "$p = @(Get-AppxPackage -Name $name -ErrorAction SilentlyContinue | "
        "Where-Object { $_.Name -eq $name }); "
        "if ($p.Count -ne 1) { exit 3 }; "
        "$p[0].PackageFamilyName"
    )
    try:
        result = subprocess.run(
            [executable, "-NoProfile", "-NonInteractive", "-Command", command],
            capture_output=True,
            text=True,
            timeout=15,
            check=False,
        )
    except (OSError, subprocess.SubprocessError):
        return None
    if result.returncode != 0:
        return None
    lines = [line.strip() for line in result.stdout.splitlines() if line.strip()]
    if len(lines) != 1 or FAMILY_RE.fullmatch(lines[0]) is None:
        return None
    return lines[0]


def default_localstate_path(package_name: str) -> str:
    local_app_data = os.environ.get("LOCALAPPDATA")
    if not local_app_data or not local_app_data.strip():
        raise ScriptError("无法确定当前用户的 LOCALAPPDATA")
    packages = os.path.join(os.path.abspath(local_app_data), "Packages")
    family = query_package_family(package_name)
    if family:
        candidate = os.path.join(packages, family, "LocalState")
        st = lstat_quiet(candidate)
        if st is not None and is_directory_stat(st):
            return candidate

    matches: list[str] = []
    entries = sorted_entries(packages)
    if entries:
        for entry in entries:
            if not entry.name.startswith(package_name + "_"):
                continue
            st = safe_stat(entry)
            if st is None or not is_directory_stat(st):
                continue
            local_state = os.path.join(entry.path, "LocalState")
            lst = lstat_quiet(local_state)
            if lst is not None and is_directory_stat(lst):
                matches.append(local_state)
    if len(matches) == 1:
        return matches[0]
    if len(matches) > 1:
        raise ScriptError(f"发现多个 {package_name} 包候选目录，请使用 --source 指定源目录")
    raise ScriptError(f"未找到当前用户安装的 {package_name} 包，请使用 --source 指定源目录")


def resolve_source_with_container(source_arg: str | None, package_name: str) -> tuple[str, str]:
    if source_arg is None:
        local_state = default_localstate_path(package_name)
        candidate_root = os.path.join(local_state, "Mime")
        container = local_state
    else:
        candidate_root = absolute_path(source_arg)
        container = candidate_root
        st = lstat_quiet(candidate_root)
        if st is None:
            raise ScriptError("源目录不存在")
        assert_safe_existing_chain(candidate_root, "源")
        st = lstat_quiet(candidate_root)
        if st is None or not is_directory_stat(st):
            raise ScriptError("源目录不存在或不是普通目录")
        if os.path.basename(candidate_root).casefold() != "mime":
            child = os.path.join(candidate_root, "Mime")
            child_st = lstat_quiet(child)
            if child_st is not None and is_directory_stat(child_st):
                candidate_root = child
    root = candidate_root
    assert_safe_existing_chain(root, "源")
    st = lstat_quiet(root)
    if st is None:
        raise ScriptError("源目录不存在")
    if not is_directory_stat(st):
        raise ScriptError("源目录不存在或不是普通目录")
    return os.path.abspath(root), os.path.abspath(container)


def resolve_source(source_arg: str | None, package_name: str) -> str:
    return resolve_source_with_container(source_arg, package_name)[0]


def is_same_or_within(parent: str, child: str) -> bool:
    parent_norm = os.path.normcase(os.path.abspath(parent))
    child_norm = os.path.normcase(os.path.abspath(child))
    if parent_norm == child_norm:
        return True
    try:
        return os.path.commonpath([parent_norm, child_norm]) == parent_norm
    except ValueError:
        return False


def prepare_destination(destination_arg: str, source_root: str, source_container: str | None = None) -> str:
    destination = absolute_path(destination_arg)
    assert_safe_existing_chain(destination, "目标")
    protected_roots = [source_root]
    if source_container is not None:
        protected_roots.append(source_container)
    for protected_root in protected_roots:
        if is_same_or_within(protected_root, destination) or is_same_or_within(destination, protected_root):
            raise ScriptError("目标目录不能与源目录相同或互相嵌套")
    st = lstat_quiet(destination)
    if st is None:
        try:
            os.makedirs(destination, exist_ok=True)
        except OSError as exc:
            raise ScriptError("无法创建目标目录") from exc
        assert_safe_existing_chain(destination, "目标")
        st = lstat_quiet(destination)
    if st is None or not is_directory_stat(st):
        raise ScriptError("目标路径不是普通目录")
    return os.path.abspath(destination)


def split_document_name(raw_name: str) -> tuple[str, str] | None:
    name = raw_name.replace("\\", "/").rsplit("/", 1)[-1]
    name = name.strip().rstrip(" .")
    if not name:
        return None
    stem, extension = os.path.splitext(name)
    lower_extension = extension.lower()
    if lower_extension not in ALLOWED_EXTENSIONS:
        return None
    return stem, lower_extension


def sanitize_stem(stem: str) -> str:
    cleaned = INVALID_WINDOWS_CHARS_RE.sub("_", stem)
    cleaned = "".join("_" if not character.isprintable() else character for character in cleaned)
    cleaned = cleaned.strip(" .")[:MAX_NAME_STEM].strip(" .")
    if not cleaned:
        cleaned = "attachment"
    if cleaned.split(".", 1)[0].upper() in RESERVED_NAMES:
        cleaned = ("_" + cleaned)[:MAX_NAME_STEM].strip(" .") or "attachment"
    return cleaned


def leaf_parts(message):
    stack = [message]
    while stack:
        part = stack.pop()
        try:
            if part.get_content_type() == "message/rfc822":
                continue
            if part.is_multipart():
                payload = part.get_payload()
                if isinstance(payload, list):
                    stack.extend(reversed(payload))
                continue
        except Exception:
            continue
        yield part


def scan_existing_destination(destination: str) -> set[str]:
    hashes: set[str] = set()
    entries = sorted_entries(destination)
    if entries is None:
        raise ScriptError("无法读取目标目录")
    scanned = 0
    for entry in entries:
        if scanned >= MAX_DEST_SCAN_FILES:
            break
        st = safe_stat(entry)
        if st is None or is_reparse_stat(st) or not stat.S_ISREG(st.st_mode):
            continue
        if os.path.splitext(entry.name)[1].lower() not in ALLOWED_EXTENSIONS:
            continue
        if st.st_size <= 0 or st.st_size > MAX_ATTACHMENT_BYTES:
            continue
        scanned += 1
        digest = hashlib.sha256()
        read_bytes = 0
        try:
            with open(entry.path, "rb") as handle:
                while True:
                    chunk = handle.read(COPY_CHUNK)
                    if not chunk:
                        break
                    read_bytes += len(chunk)
                    if read_bytes > MAX_ATTACHMENT_BYTES:
                        break
                    digest.update(chunk)
            if read_bytes <= MAX_ATTACHMENT_BYTES:
                hashes.add(digest.hexdigest())
        except OSError:
            continue
    return hashes


def write_new_file(destination: str, stem: str, extension: str, data: bytes) -> bool:
    for index in range(1, 1001):
        filename = f"{stem}{extension}" if index == 1 else f"{stem} ({index}){extension}"
        path = os.path.join(destination, filename)
        if lstat_quiet(path) is not None:
            continue
        flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_BINARY", 0)
        try:
            descriptor = os.open(path, flags, 0o600)
        except FileExistsError:
            continue
        except OSError:
            return False
        try:
            with os.fdopen(descriptor, "wb") as handle:
                handle.write(data)
                handle.flush()
                os.fsync(handle.fileno())
            return True
        except OSError:
            try:
                os.unlink(path)
            except OSError:
                pass
            return False
    return False


def process_part(part, stats: Stats, seen_hashes: set[str], apply: bool, destination: str | None) -> None:
    try:
        raw_name = part.get_filename()
    except Exception:
        stats.missing_or_corrupt += 1
        return
    if not isinstance(raw_name, str) or not raw_name.strip():
        return
    parsed_name = split_document_name(raw_name)
    if parsed_name is None:
        return
    stem, extension = parsed_name
    stats.document_attachments += 1

    try:
        payload = part.get_payload(decode=True)
    except Exception:
        stats.missing_or_corrupt += 1
        return
    if not isinstance(payload, (bytes, bytearray)):
        stats.missing_or_corrupt += 1
        return
    if BASE64_DEFECTS and any(isinstance(defect, BASE64_DEFECTS) for defect in getattr(part, "defects", ())):
        stats.missing_or_corrupt += 1
        return
    data = bytes(payload)
    if not data:
        stats.missing_or_corrupt += 1
        return
    if len(data) > MAX_ATTACHMENT_BYTES:
        stats.skipped_too_large += 1
        return

    digest = hashlib.sha256(data).hexdigest()
    if digest in seen_hashes:
        stats.skipped_duplicate += 1
        return
    stats.exportable += 1
    if not apply:
        seen_hashes.add(digest)
        return

    sanitized_stem = sanitize_stem(stem)
    if destination is not None and write_new_file(destination, sanitized_stem, extension, data):
        seen_hashes.add(digest)
        stats.exported += 1
    else:
        stats.skipped_write += 1


def process_message_dir(
    message_dir: str,
    keyword_fold: str | None,
    stats: Stats,
    seen_hashes: set[str],
    apply: bool,
    destination: str | None,
) -> None:
    entries = sorted_entries(message_dir)
    if entries is None:
        stats.missing_or_corrupt += 1
        return
    mail_entry = next((entry for entry in entries if entry.name.casefold() == MAIL_FILE_NAME), None)
    if mail_entry is None:
        stats.missing_or_corrupt += 1
        return
    st = safe_stat(mail_entry)
    if st is None:
        stats.missing_or_corrupt += 1
        return
    if is_reparse_stat(st):
        stats.skipped_link += 1
        return
    if not stat.S_ISREG(st.st_mode):
        stats.missing_or_corrupt += 1
        return
    if st.st_size > MAX_EML_BYTES:
        stats.skipped_too_large += 1
        return
    try:
        with open(mail_entry.path, "rb") as handle:
            data = handle.read(MAX_EML_BYTES + 1)
    except OSError:
        stats.missing_or_corrupt += 1
        return
    if len(data) > MAX_EML_BYTES:
        stats.skipped_too_large += 1
        return
    if not data.strip():
        stats.missing_or_corrupt += 1
        return
    try:
        message = BytesParser(policy=email.policy.default).parsebytes(data)
    except Exception:
        stats.missing_or_corrupt += 1
        return
    if MISSING_HEADER_DEFECT is not None and any(
        isinstance(defect, MISSING_HEADER_DEFECT) for defect in getattr(message, "defects", ())
    ):
        stats.missing_or_corrupt += 1
        return
    try:
        subject_header = message.get("Subject")
        subject = "" if subject_header is None else str(subject_header)
    except Exception:
        stats.missing_or_corrupt += 1
        return

    stats.valid_messages += 1
    if keyword_fold is not None and keyword_fold not in subject.casefold():
        return
    stats.subject_matches += 1
    for part in leaf_parts(message):
        process_part(part, stats, seen_hashes, apply, destination)


def scan_source(
    root: str,
    keyword_fold: str | None,
    stats: Stats,
    seen_hashes: set[str],
    apply: bool,
    destination: str | None,
) -> None:
    accounts = sorted_entries(root)
    if accounts is None:
        raise ScriptError("无法读取源目录")
    for account in accounts:
        st = safe_stat(account)
        if st is None:
            stats.missing_or_corrupt += 1
            continue
        if is_reparse_stat(st):
            stats.skipped_link += 1
            continue
        if not stat.S_ISDIR(st.st_mode) or not is_guid(account.name):
            continue
        messages = sorted_entries(account.path)
        if messages is None:
            stats.missing_or_corrupt += 1
            continue
        for message_entry in messages:
            mst = safe_stat(message_entry)
            if mst is None:
                stats.missing_or_corrupt += 1
                continue
            if is_reparse_stat(mst):
                stats.skipped_link += 1
                continue
            if not stat.S_ISDIR(mst.st_mode) or not is_guid(message_entry.name):
                continue
            stats.message_dirs += 1
            process_message_dir(message_entry.path, keyword_fold, stats, seen_hashes, apply, destination)


def print_counts(stats: Stats) -> None:
    rows = (
        ("邮件目录", stats.message_dirs),
        ("有效邮件", stats.valid_messages),
        ("损坏或缺失", stats.missing_or_corrupt),
        ("主题匹配", stats.subject_matches),
        ("文档附件", stats.document_attachments),
        ("跳过-重复", stats.skipped_duplicate),
        ("跳过-超限", stats.skipped_too_large),
        ("跳过-链接", stats.skipped_link),
        ("跳过-写入失败", stats.skipped_write),
        ("可导出", stats.exportable),
        ("已导出", stats.exported),
    )
    for label, value in rows:
        print(f"{label}: {value}")


def build_parser() -> ChineseArgumentParser:
    parser = ChineseArgumentParser(
        prog=os.path.basename(__file__),
        add_help=False,
        formatter_class=argparse.RawDescriptionHelpFormatter,
        description=(
            "从本地 Agent Mail 的 Mime 存储中导出命名文档附件（仅 PDF、DOCX、XLSX、CSV）。\n"
            "默认仅预演并输出计数；只有同时指定 --apply 与 --destination 才会写入文件。\n"
            "只读取 <账户GUID>\\<邮件GUID>\\mail.eml，不访问网络、不修改源目录、\n"
            "不遍历符号链接或目录联接；输出只含计数，不输出主题或文件名。\n"
            "默认使用 Debug 包配置（AgentWork.AgentMail.Debug）；显式选择 AgentMailSideload 时\n"
            "只使用 AgentWork.AgentMail 本地旁加载包的数据，不跨配置回退或混用。\n"
            "--source 覆盖包查找，直接使用指定的 Mime 目录或 LocalState 目录。"
        ),
        epilog=(
            "示例:\n"
            "  python Export-AgentMailAttachments.py --keyword 发票\n"
            "  python Export-AgentMailAttachments.py --package-profile AgentMailSideload --keyword 发票\n"
            "  python Export-AgentMailAttachments.py --source C:\\temp\\Mime --keyword 发票 --apply --destination C:\\temp\\export\n\n"
            "限制: 单封邮件最大 64 MiB，单个附件最大 32 MiB；超限、缺失、重复或损坏的数据会跳过。\n"
            "默认源目录: 当前用户所选包配置的 LocalState\\Mime；Debug 对应 AgentWork.AgentMail.Debug 包，\n"
            "AgentMailSideload 对应 AgentWork.AgentMail 本地旁加载包。"
        ),
    )
    parser._positionals.title = "参数"
    parser._optionals.title = "选项"
    parser.add_argument("-h", "--help", action="help", help="显示此帮助信息并退出")
    parser.add_argument(
        "--package-profile",
        "--profile",
        dest="package_profile",
        default=DEFAULT_PACKAGE_PROFILE,
        type=parse_package_profile,
        metavar="{Debug,AgentMailSideload}",
        help="包配置：Debug（默认，AgentWork.AgentMail.Debug）或 AgentMailSideload（AgentWork.AgentMail 本地旁加载包）；不会跨配置回退或混用。",
    )
    parser.add_argument(
        "--source",
        metavar="目录",
        help="源 Mime 目录（用于合成测试或覆盖包查找）；也可指向包含 Mime 子目录的 LocalState。",
    )
    parser.add_argument(
        "--keyword",
        metavar="关键词",
        help="按邮件主题进行不区分大小写的子串筛选。",
    )
    parser.add_argument(
        "--apply",
        action="store_true",
        help="执行导出；省略时仅预演并输出计数。",
    )
    parser.add_argument(
        "--destination",
        metavar="目录",
        help="导出目标目录；必须与 --apply 同时使用，不能与源目录相同或互相嵌套。",
    )
    return parser


def main(argv: list[str] | None = None) -> int:
    parser = build_parser()
    args = parser.parse_args(argv)
    if args.apply and not args.destination:
        parser.error("使用 --apply 时必须指定 --destination")
    if args.destination is not None and not args.apply:
        parser.error("--destination 只能与 --apply 一起使用")
    if args.destination is not None and not args.destination.strip():
        parser.error("--destination 不能为空")
    if args.keyword is not None and not args.keyword.strip():
        parser.error("--keyword 不能为空")
    keyword_fold = None if args.keyword is None else args.keyword.casefold()
    _, package_name = PACKAGE_PROFILES[args.package_profile]

    try:
        source_root, source_container = resolve_source_with_container(args.source, package_name)
        destination = None
        seen_hashes: set[str] = set()
        if args.apply:
            destination = prepare_destination(args.destination, source_root, source_container)
            seen_hashes.update(scan_existing_destination(destination))

        stats = Stats()
        scan_source(source_root, keyword_fold, stats, seen_hashes, args.apply, destination)
        print_counts(stats)
        return 0
    except ScriptError as exc:
        print(f"错误: {exc}", file=sys.stderr)
        return 1
    except KeyboardInterrupt:
        print("错误: 已中断", file=sys.stderr)
        return 130
    except Exception:
        print("错误: 运行失败", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())