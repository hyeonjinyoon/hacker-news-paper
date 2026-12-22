#!/usr/bin/env python3

import argparse
import json
import sys
import tempfile
import unicodedata
from pathlib import Path

import numpy as np
import onnx
import onnxruntime as ort
import torch
from huggingface_hub import HfApi, snapshot_download
from onnx import TensorProto, helper, numpy_helper
from onnxruntime.quantization.matmul_nbits_quantizer import DefaultWeightOnlyQuantConfig, MatMulNBitsQuantizer
from transformers import AutoModel, AutoTokenizer

ROOT = Path(__file__).resolve().parent.parent
DEFAULT_REPO = "Qwen/Qwen3-Embedding-0.6B"

MIN_SCORE = {
    "Qwen/Qwen3-Embedding-0.6B": {"en": 0.37, "ko": 0.33, "zh": 0.34},
}
RELEVANCE_SCORE = {
    "Qwen/Qwen3-Embedding-0.6B": {"en": 0.34, "ko": 0.30, "zh": 0.31},
}

QUERIES = [
    "쿠버네티스 비용 줄이기",
    "AI 코딩 도구",
    "开源数据库性能",
    "rust memory safety",
]

DOCUMENTS = [
    "Show HN: I built a tiny SQLite-backed queue in 300 lines of Go",
    "**In one line: usage-billed services should ship with a hard spending cap that is on by default.**",
    "### HN discussion\n- Some said the cloud vendors moved far too late; others replied that billing data lags, so an instant cutoff is hard.",
    "Developer Simon Willison argues that as coding agents let anyone build apps on paid APIs, runaway services that "
    "rack up huge bills overnight will become more common. AWS (September) and Google Cloud (July) both shipped "
    "spending limits, so the industry is moving the same way.[^1]\n\n[^1]: Lifting the cap should be an explicit opt-in.",
    "It's what they'd've done; we'll see. DON'T PANIC — it isn't 'that' bad… “curly quotes” and ‘single’ ones.",
    "C++23 vs C#, .NET 10 and Node.js v24.1.0: throughput up 37.5% and p99 latency 120ms → 85ms.",
    "See https://example.com/path?q=1&lang=en#section or mail someone@example.org for details.",
    "fn main() {\n    println!(\"Hello, world!\");\n}\t tab and  two   spaces\r\n\r\nnew paragraph",
    "ＦＵＬＬ　ＷＩＤＴＨ　ｔｅｘｔ，　①②③　ﬁ ligature　™ ½ ㎏ ㈜ ℃",
    "\u1112\u1161\u11ab\u1100\u1173\u11af 자모로 풀어 쓴 한글, e\u0301 combining accent",
    "emoji 🚀🔥👨‍👩‍👧 and symbols → ← ≠ · 日本語のテキストと中文文本 그리고 한국어. Ελληνικά, русский, العربية, हिन्दी.",
    "Apple unveiled the new MacBook Pro. The M5 chip's GPU is much faster than the previous generation's.",
    "word " * 1000,
]



def main():
    parser = argparse.ArgumentParser(description="임베딩 모델을 ONNX로 바꿔 data/models/에 둔다.")
    parser.add_argument("repo", nargs="?", default=DEFAULT_REPO, help=f"Hugging Face 모델 저장소 (기본값: {DEFAULT_REPO})")
    parser.add_argument("--name", help="data/models/ 아래 폴더 이름 (기본값: 저장소 이름)")
    parser.add_argument("--out", type=Path, help="모델 폴더 위치 (기본값: data/models/{이름})")
    parser.add_argument("--max-tokens", type=int, default=512, help="글 하나에서 쓰는 최대 토큰 수 (기본값: 512)")
    args = parser.parse_args()

    name = args.name or args.repo.split("/")[-1]
    out = (args.out or ROOT / "data" / "models" / name).resolve()

    print(f"받는 중: {args.repo}")
    revision = HfApi().model_info(args.repo).sha
    src = Path(snapshot_download(args.repo, revision=revision,
                                 allow_patterns=["*.json", "model.safetensors", "vocab.json", "merges.txt"]))

    pooling = read_pooling(src)
    query_prefix = read_query_prefix(src)
    print(f"벡터 고르기: {pooling}, 검색어 접두어: {query_prefix!r}")

    tokenizer = AutoTokenizer.from_pretrained(src)
    kind, pre_tokenizer = read_tokenizer(src)
    prefix_ids, suffix_ids = special_ids(tokenizer)
    model = AutoModel.from_pretrained(src, attn_implementation="eager").float().eval()
    dimensions = model.config.hidden_size

    samples = [query_prefix + q for q in QUERIES] + DOCUMENTS
    texts = [nfc(t) for t in samples]
    ids = [tokenizer(t, truncation=True, max_length=args.max_tokens)["input_ids"] for t in texts]
    reference = embed_torch(model, pooling, ids)

    out.mkdir(parents=True, exist_ok=True)
    target = out / "model.onnx"
    with tempfile.TemporaryDirectory() as tmp:
        fp32_path = Path(tmp) / "model.onnx"
        export(model, pooling, fp32_path)
        print("크기를 줄이는 중")
        compact = quantize(onnx.load(str(fp32_path)))
        partial = out / "model.onnx.tmp"
        onnx.save_model(compact, str(partial), save_as_external_data=False)

    vectors = embed_onnx(partial, ids)
    cosines = (reference * vectors).sum(axis=1)
    print(f"원래 모델과 벡터의 코사인 유사도: 최소 {cosines.min():.4f}, 평균 {cosines.mean():.4f}")
    if cosines.min() < 0.995:
        partial.unlink()
        sys.exit("줄인 모델의 벡터가 원래 모델과 너무 다릅니다.")
    partial.replace(target)

    for file in ["tokenizer.json", "vocab.json", "merges.txt"] if kind == "bpe" else ["tokenizer.json"]:
        (out / file).write_bytes((src / file).read_bytes())
    config = {
        "source": args.repo,
        "revision": revision,
        "pooling": pooling,
        "quantization": "MatMulNBits 8bit block 32 (accuracy level 4), word embeddings fp16",
        "dimensions": dimensions,
        "maxTokens": args.max_tokens,
        "queryPrefix": query_prefix,
        "documentPrefix": "",
        "minScore": MIN_SCORE.get(args.repo, {}).get("en", 0.25),
        "minScoreByLang": {k: v for k, v in MIN_SCORE.get(args.repo, {}).items() if k != "en"},
        "relevanceScore": RELEVANCE_SCORE.get(args.repo, {}).get("en", 0.25),
        "relevanceScoreByLang": {k: v for k, v in RELEVANCE_SCORE.get(args.repo, {}).items() if k != "en"},
        "tokenizer": kind,
        "preTokenizer": pre_tokenizer,
        "prefixIds": prefix_ids,
        "suffixIds": suffix_ids,
        "padId": tokenizer.pad_token_id,
    }
    (out / "embedding.json").write_text(json.dumps(config, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    check = [{"text": t, "ids": i, "embedding": [round(float(x), 6) for x in v]} for t, i, v in zip(samples, ids, vectors)]
    (out / "check.json").write_text(json.dumps(check, ensure_ascii=False) + "\n", encoding="utf-8")

    size = target.stat().st_size / 1024 / 1024
    print(f"완료: {out} (model.onnx {size:.0f}MB, {dimensions}차원)")
    print("확인: dotnet run --project src/HnPaper.Web -- semantic-check" + (f" --model {name}" if args.repo != DEFAULT_REPO else ""))


def nfc(text: str) -> str:
    return unicodedata.normalize("NFC", text)


def read_pooling(src: Path) -> str:
    path = src / "1_Pooling" / "config.json"
    if not path.exists():
        return "cls"
    config = json.loads(path.read_text(encoding="utf-8"))
    if config.get("pooling_mode_cls_token"):
        return "cls"
    if config.get("pooling_mode_mean_tokens"):
        return "mean"
    if config.get("pooling_mode_lasttoken"):
        return "lasttoken"
    sys.exit(f"지원하지 않는 벡터 고르기 방식입니다: {config}")


def read_tokenizer(src: Path) -> tuple[str, str | None]:
    config = json.loads((src / "tokenizer.json").read_text(encoding="utf-8"))
    kind = config["model"]["type"]
    if kind == "Unigram":
        return "unigram", None
    pre = config.get("pre_tokenizer") or {}
    steps = pre.get("pretokenizers", [pre])
    split = next((p for p in steps if p.get("type") == "Split" and "Regex" in p.get("pattern", {})), None)
    byte_level = any(p.get("type") == "ByteLevel" for p in steps)
    if kind != "BPE" or split is None or not byte_level or not (src / "vocab.json").exists() or not (src / "merges.txt").exists():
        sys.exit(f"지원하지 않는 토크나이저입니다: {kind}, {json.dumps(pre)[:200]}")
    return "bpe", split["pattern"]["Regex"]


def special_ids(tokenizer) -> tuple[list[int], list[int]]:
    bare = tokenizer("hello", add_special_tokens=False)["input_ids"]
    full = tokenizer("hello")["input_ids"]
    at = next(i for i in range(len(full)) if full[i:i + len(bare)] == bare)
    return full[:at], full[at + len(bare):]


def read_query_prefix(src: Path) -> str:
    path = src / "config_sentence_transformers.json"
    if not path.exists():
        return ""
    return (json.loads(path.read_text(encoding="utf-8")).get("prompts") or {}).get("query", "")


class Embedder(torch.nn.Module):
    def __init__(self, model, pooling: str):
        super().__init__()
        self.model = model
        self.pooling = pooling

    def forward(self, input_ids, attention_mask):
        hidden = self.model(input_ids=input_ids, attention_mask=attention_mask).last_hidden_state
        if self.pooling == "cls":
            pooled = hidden[:, 0]
        elif self.pooling == "lasttoken":
            last = attention_mask.sum(dim=1) - 1
            pooled = hidden[torch.arange(hidden.shape[0]), last]
        else:
            mask = attention_mask.unsqueeze(-1).to(hidden.dtype)
            pooled = (hidden * mask).sum(dim=1) / mask.sum(dim=1).clamp(min=1e-9)
        return torch.nn.functional.normalize(pooled, p=2, dim=-1)


def export(model, pooling: str, path: Path):
    print("ONNX로 바꾸는 중")
    ids = torch.tensor([[0, 6, 2], [0, 7, 2]], dtype=torch.long)
    mask = torch.ones_like(ids)
    kwargs = dict(
        input_names=["input_ids", "attention_mask"],
        output_names=["embedding"],
        dynamic_axes={"input_ids": {0: "batch", 1: "sequence"}, "attention_mask": {0: "batch", 1: "sequence"},
                      "embedding": {0: "batch"}},
        opset_version=17,
        external_data=True,
    )
    with torch.no_grad():
        try:
            torch.onnx.export(Embedder(model, pooling), (ids, mask), str(path), dynamo=False, **kwargs)
        except TypeError:
            torch.onnx.export(Embedder(model, pooling), (ids, mask), str(path), **kwargs)


def quantize(model: onnx.ModelProto) -> onnx.ModelProto:
    initializers = {i.name: i for i in model.graph.initializer}
    for node in list(model.graph.node):
        table = initializers.get(node.input[0]) if node.op_type == "Gather" else None
        if table is None or not table.dims or table.dims[0] < 100_000:
            continue
        half = numpy_helper.from_array(numpy_helper.to_array(table).astype(np.float16), table.name + "_fp16")
        model.graph.initializer.remove(table)
        model.graph.initializer.append(half)
        output = node.output[0]
        node.input[0] = half.name
        node.output[0] = output + "_fp16"
        cast = helper.make_node("Cast", [output + "_fp16"], [output], to=TensorProto.FLOAT, name=node.name + "_to_fp32")
        model.graph.node.insert(list(model.graph.node).index(node) + 1, cast)

    config = DefaultWeightOnlyQuantConfig(block_size=32, is_symmetric=True, bits=8, accuracy_level=4)
    quantizer = MatMulNBitsQuantizer(model, block_size=32, is_symmetric=True, accuracy_level=4, algo_config=config)
    quantizer.process()
    return quantizer.model.model


def embed_torch(model, pooling: str, ids_list: list[list[int]]) -> np.ndarray:
    embedder = Embedder(model, pooling)
    rows = []
    with torch.no_grad():
        for ids in ids_list:
            tensor = torch.tensor([ids], dtype=torch.long)
            rows.append(embedder(tensor, torch.ones_like(tensor))[0].numpy())
    return np.stack(rows)


def embed_onnx(path: Path, ids_list: list[list[int]]) -> np.ndarray:
    session = ort.InferenceSession(str(path), providers=["CPUExecutionProvider"])
    rows = []
    for ids in ids_list:
        array = np.array([ids], dtype=np.int64)
        rows.append(session.run(["embedding"], {"input_ids": array, "attention_mask": np.ones_like(array)})[0][0])
    return np.stack(rows)


if __name__ == "__main__":
    main()
