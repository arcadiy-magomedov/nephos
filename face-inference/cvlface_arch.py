"""Pure-PyTorch MIT-licensed CVLFace model architectures for zero-pickle safetensors ONNX export.

Derived from Minchul Kim's CVLFace (MIT License, CVPR 2024 KP-RPE / CVPR 2022 AdaFace):
- minchul/cvlface_DFA_mobilenet @ 8317e6dda53d91e7074979923144c2cc08906a33
- minchul/cvlface_adaface_vit_base_kprpe_webface12m @ daefd5012d369588bd214fbaf4cc6b1d286e7066
Only imported during build/export (never imported by the ONNX Runtime inference container).
"""

from __future__ import annotations

import math
from itertools import product

import torch
import torch.nn as nn
import torch.nn.functional as F

# ---------------------------------------------------------------------------
# CVLFace Differentiable Face Aligner (MobileNet0.25 + FPN + SSH + MLP-Mixer)
# ---------------------------------------------------------------------------


def _conv_bn(inp: int, oup: int, stride: int = 1, leaky: float = 0.0) -> nn.Sequential:
    return nn.Sequential(
        nn.Conv2d(inp, oup, 3, stride, 1, bias=False),
        nn.BatchNorm2d(oup),
        nn.LeakyReLU(negative_slope=leaky, inplace=True),
    )


def _conv_bn_no_relu(inp: int, oup: int, stride: int) -> nn.Sequential:
    return nn.Sequential(
        nn.Conv2d(inp, oup, 3, stride, 1, bias=False),
        nn.BatchNorm2d(oup),
    )


def _conv_bn_1x1(inp: int, oup: int, stride: int, leaky: float = 0.0) -> nn.Sequential:
    return nn.Sequential(
        nn.Conv2d(inp, oup, 1, stride, padding=0, bias=False),
        nn.BatchNorm2d(oup),
        nn.LeakyReLU(negative_slope=leaky, inplace=True),
    )


def _conv_dw(inp: int, oup: int, stride: int, leaky: float = 0.1) -> nn.Sequential:
    return nn.Sequential(
        nn.Conv2d(inp, inp, 3, stride, 1, groups=inp, bias=False),
        nn.BatchNorm2d(inp),
        nn.LeakyReLU(negative_slope=leaky, inplace=True),
        nn.Conv2d(inp, oup, 1, 1, 0, bias=False),
        nn.BatchNorm2d(oup),
        nn.LeakyReLU(negative_slope=leaky, inplace=True),
    )


class _MobileNetV1(nn.Module):
    def __init__(self) -> None:
        super().__init__()
        self.stage1 = nn.Sequential(
            _conv_bn(3, 8, 2, leaky=0.1),
            _conv_dw(8, 16, 1),
            _conv_dw(16, 32, 2),
            _conv_dw(32, 32, 1),
            _conv_dw(32, 64, 2),
            _conv_dw(64, 64, 1),
        )
        self.stage2 = nn.Sequential(
            _conv_dw(64, 128, 2),
            _conv_dw(128, 128, 1),
            _conv_dw(128, 128, 1),
            _conv_dw(128, 128, 1),
            _conv_dw(128, 128, 1),
            _conv_dw(128, 128, 1),
        )
        self.stage3 = nn.Sequential(
            _conv_dw(128, 256, 2),
            _conv_dw(256, 256, 1),
        )

    def forward(self, x: torch.Tensor) -> tuple[torch.Tensor, torch.Tensor, torch.Tensor]:
        s1 = self.stage1(x)
        s2 = self.stage2(s1)
        s3 = self.stage3(s2)
        return s1, s2, s3


class _FPN(nn.Module):
    def __init__(self, in_channels: list[int], out_channels: int) -> None:
        super().__init__()
        leaky = 0.1 if out_channels <= 64 else 0.0
        self.output1 = _conv_bn_1x1(in_channels[0], out_channels, stride=1, leaky=leaky)
        self.output2 = _conv_bn_1x1(in_channels[1], out_channels, stride=1, leaky=leaky)
        self.output3 = _conv_bn_1x1(in_channels[2], out_channels, stride=1, leaky=leaky)
        self.merge1 = _conv_bn(out_channels, out_channels, leaky=leaky)
        self.merge2 = _conv_bn(out_channels, out_channels, leaky=leaky)

    def forward(self, features: tuple[torch.Tensor, torch.Tensor, torch.Tensor]) -> list[torch.Tensor]:
        o1 = self.output1(features[0])
        o2 = self.output2(features[1])
        o3 = self.output3(features[2])
        o2 = self.merge2(o2 + F.interpolate(o3, size=[o2.size(2), o2.size(3)], mode="nearest"))
        o1 = self.merge1(o1 + F.interpolate(o2, size=[o1.size(2), o1.size(3)], mode="nearest"))
        return [o1, o2, o3]


class _SSH(nn.Module):
    def __init__(self, in_channel: int, out_channel: int) -> None:
        super().__init__()
        leaky = 0.1 if out_channel <= 64 else 0.0
        self.conv3X3 = _conv_bn_no_relu(in_channel, out_channel // 2, stride=1)
        self.conv5X5_1 = _conv_bn(in_channel, out_channel // 4, stride=1, leaky=leaky)
        self.conv5X5_2 = _conv_bn_no_relu(out_channel // 4, out_channel // 4, stride=1)
        self.conv7X7_2 = _conv_bn(out_channel // 4, out_channel // 4, stride=1, leaky=leaky)
        self.conv7x7_3 = _conv_bn_no_relu(out_channel // 4, out_channel // 4, stride=1)

    def forward(self, x: torch.Tensor) -> torch.Tensor:
        c3 = self.conv3X3(x)
        c5_1 = self.conv5X5_1(x)
        c5 = self.conv5X5_2(c5_1)
        c7 = self.conv7x7_3(self.conv7X7_2(c5_1))
        return F.relu(torch.cat([c3, c5, c7], dim=1))


class _Head(nn.Module):
    def __init__(self, in_channels: int, out_per_anchor: int, num_anchors: int = 2) -> None:
        super().__init__()
        self.out_per_anchor = out_per_anchor
        self.conv1x1 = nn.Conv2d(in_channels, num_anchors * out_per_anchor, kernel_size=1, stride=1, padding=0)

    def forward(self, x: torch.Tensor) -> torch.Tensor:
        out = self.conv1x1(x).permute(0, 2, 3, 1).contiguous()
        return out.view(out.shape[0], -1, self.out_per_anchor)


class _MixerMlp(nn.Module):
    def __init__(self, in_features: int, hidden_features: int) -> None:
        super().__init__()
        self.fc1 = nn.Linear(in_features, hidden_features)
        self.act = nn.GELU()
        self.fc2 = nn.Linear(hidden_features, in_features)

    def forward(self, x: torch.Tensor) -> torch.Tensor:
        return self.fc2(self.act(self.fc1(x)))


class _MixerBlock(nn.Module):
    def __init__(self, dim: int = 16, seq_len: int = 1050) -> None:
        super().__init__()
        self.norm1 = nn.LayerNorm(dim)
        self.mlp_tokens = _MixerMlp(seq_len, int(dim * 0.5))
        self.norm2 = nn.LayerNorm(dim)
        self.mlp_channels = _MixerMlp(dim, int(dim * 4.0))

    def forward(self, x: torch.Tensor) -> torch.Tensor:
        x = x + self.mlp_tokens(self.norm1(x).transpose(1, 2)).transpose(1, 2)
        x = x + self.mlp_channels(self.norm2(x))
        return x


def _build_dfa_priors(image_size: int = 160) -> torch.Tensor:
    min_sizes = [[64, 80], [96, 112], [128, 144]]
    steps = [8, 16, 32]
    anchors: list[float] = []
    for step, sizes in zip(steps, min_sizes, strict=True):
        fm = math.ceil(image_size / step)
        for i, j in product(range(fm), range(fm)):
            for min_size in sizes:
                s = min_size / image_size
                cx = (j + 0.5) * step / image_size
                cy = (i + 0.5) * step / image_size
                anchors.extend([cx, cy, s, s])
    return torch.tensor(anchors, dtype=torch.float32).view(-1, 4)


class DfaMobilenetAligner(nn.Module):
    """Exportable DFA MobileNet0.25 taking [B, 3, 160, 160] RGB in [-1, 1] -> [B, 16] (bbox4, cls2, ldmk10)."""

    def __init__(self, image_size: int = 160) -> None:
        super().__init__()
        self.body = _MobileNetV1()
        self.fpn = _FPN([64, 128, 256], 64)
        self.ssh1 = _SSH(64, 64)
        self.ssh2 = _SSH(64, 64)
        self.ssh3 = _SSH(64, 64)
        self.ClassHead = nn.ModuleList([_Head(64, 2) for _ in range(3)])
        self.BboxHead = nn.ModuleList([_Head(64, 4) for _ in range(3)])
        self.LandmarkHead = nn.ModuleList([_Head(64, 10) for _ in range(3)])
        self.aggregator = nn.Sequential(
            _MixerBlock(16, 1050),
            _MixerBlock(16, 1050),
            _MixerBlock(16, 1050),
            nn.Linear(16, 1),
        )
        self.register_buffer("_priors", _build_dfa_priors(image_size), persistent=False)

    def forward(self, rgb_crop: torch.Tensor) -> torch.Tensor:
        x_bgr = rgb_crop.flip(1)
        fpn = self.fpn(self.body(x_bgr))
        features = [self.ssh1(fpn[0]), self.ssh2(fpn[1]), self.ssh3(fpn[2])]
        bbox_reg = torch.cat([head(f) for head, f in zip(self.BboxHead, features, strict=True)], dim=1)
        cls_raw = torch.cat([head(f) for head, f in zip(self.ClassHead, features, strict=True)], dim=1)
        ldm_reg = torch.cat([head(f) for head, f in zip(self.LandmarkHead, features, strict=True)], dim=1)

        priors = self._priors.unsqueeze(0)
        centers = priors[:, :, :2] + bbox_reg[:, :, :2] * 0.1 * priors[:, :, 2:]
        wh = priors[:, :, 2:] * torch.exp(bbox_reg[:, :, 2:] * 0.2)
        decoded_bbox = torch.cat([centers - wh / 2.0, centers + wh / 2.0], dim=-1)
        decoded_ldmk = torch.cat(
            [priors[:, :, :2] + ldm_reg[:, :, i : i + 2] * 0.1 * priors[:, :, 2:] for i in range(0, 10, 2)],
            dim=-1,
        )
        combined = torch.cat([decoded_bbox, cls_raw, decoded_ldmk], dim=2)
        weights = F.softmax(self.aggregator(combined), dim=1)
        return torch.sum(weights * combined, dim=1)


# ---------------------------------------------------------------------------
# CVLFace AdaFace ViT-Base KP-RPE (WebFace12M, 512-D pre-normalized output)
# ---------------------------------------------------------------------------


def _piecewise_index(rel_pos: torch.Tensor, alpha: float, beta: float, gamma: float) -> torch.Tensor:
    rp_abs = rel_pos.abs()
    mask = rp_abs <= alpha
    safe_abs = torch.where(mask, torch.ones_like(rp_abs), rp_abs)
    scaled = alpha + torch.log(safe_abs / alpha) / math.log(gamma / alpha) * (beta - alpha)
    out = (torch.sign(rel_pos) * scaled.round().clamp(max=beta)).to(torch.long)
    return torch.where(mask, rel_pos.round().to(torch.long), out)


def _build_kprpe_bucket_flatten(side: int = 14, ratio: float = 1.9) -> tuple[torch.Tensor, int]:
    alpha, beta, gamma = 1.0 * ratio, 2.0 * ratio, 8.0 * ratio
    beta_int = int(beta)
    span = 2 * beta_int + 1
    num_buckets = span * span
    rows = torch.arange(side, dtype=torch.float32).view(side, 1).repeat(1, side)
    cols = torch.arange(side, dtype=torch.float32).view(1, side).repeat(side, 1)
    pos = torch.stack([rows, cols], dim=2).view(side * side, 2)
    diff = pos.unsqueeze(1) - pos.unsqueeze(0)
    r = _piecewise_index(diff[:, :, 0], alpha, beta, gamma) + beta_int
    c = _piecewise_index(diff[:, :, 1], alpha, beta, gamma) + beta_int
    buckets = (r * span + c).view(side * side, side * side)
    offset = torch.arange(0, side * side * num_buckets, num_buckets, dtype=torch.long).view(-1, 1)
    return (buckets + offset).flatten().contiguous(), num_buckets


class _VitMlp(nn.Module):
    def __init__(self, in_features: int, hidden_features: int) -> None:
        super().__init__()
        self.fc1 = nn.Linear(in_features, hidden_features)
        self.act = nn.ReLU6()
        self.fc2 = nn.Linear(hidden_features, in_features)

    def forward(self, x: torch.Tensor) -> torch.Tensor:
        return self.fc2(self.act(self.fc1(x)))


class _KprpeAttention(nn.Module):
    def __init__(self, dim: int, num_heads: int, seq_len: int) -> None:
        super().__init__()
        self.num_heads = num_heads
        self.head_dim = dim // num_heads
        self.seq_len = seq_len
        self.scale = self.head_dim**-0.5
        self.qkv = nn.Linear(dim, dim * 3, bias=False)
        self.proj = nn.Linear(dim, dim)

    def forward(self, x: torch.Tensor, rel_kp: torch.Tensor, bucket_flatten: torch.Tensor) -> torch.Tensor:
        batch, tokens, embed_dim = x.shape
        qkv = self.qkv(x).reshape(batch, tokens, 3, self.num_heads, self.head_dim).permute(2, 0, 3, 1, 4)
        q, k, v = qkv[0], qkv[1], qkv[2]
        attn = (q * self.scale) @ k.transpose(-2, -1)
        rpe_bias = rel_kp.flatten(2).index_select(2, bucket_flatten).view(batch, self.num_heads, tokens, tokens)
        attn = (attn + rpe_bias).softmax(dim=-1)
        out = (attn @ v).transpose(1, 2).reshape(batch, tokens, embed_dim)
        return self.proj(out)


class _KprpeBlock(nn.Module):
    def __init__(self, dim: int, num_heads: int, mlp_ratio: int, seq_len: int) -> None:
        super().__init__()
        self.norm1 = nn.LayerNorm(dim)
        self.attn = _KprpeAttention(dim, num_heads, seq_len)
        self.norm2 = nn.LayerNorm(dim)
        self.mlp = _VitMlp(dim, dim * mlp_ratio)

    def forward(self, x: torch.Tensor, rel_kp: torch.Tensor, bucket_flatten: torch.Tensor) -> torch.Tensor:
        x = x + self.attn(self.norm1(x), rel_kp, bucket_flatten)
        x = x + self.mlp(self.norm2(x))
        return x


class _PatchEmbed(nn.Module):
    def __init__(self, img_size: int = 112, patch_size: int = 8, embed_dim: int = 512) -> None:
        super().__init__()
        self.num_patches = (img_size // patch_size) ** 2
        self.proj = nn.Conv2d(3, embed_dim, kernel_size=patch_size, stride=patch_size)

    def forward(self, x: torch.Tensor) -> torch.Tensor:
        return self.proj(x).flatten(2).transpose(1, 2)


class VisionTransformerWithKPRPE(nn.Module):
    """Exportable ViT-Base KP-RPE taking RGB [B,3,112,112] in [-1,1] and keypoints [B,5,2] in [0,1] -> [B,512]."""

    def __init__(self) -> None:
        super().__init__()
        self.embed_dim = 512
        self.depth = 24
        self.num_heads = 16
        self.side = 14
        self.num_patches = self.side * self.side
        self.patch_embed = _PatchEmbed(img_size=112, patch_size=8, embed_dim=self.embed_dim)
        self.pos_embed = nn.Parameter(torch.zeros(1, self.num_patches, self.embed_dim))
        self.blocks = nn.ModuleList(
            [_KprpeBlock(self.embed_dim, self.num_heads, mlp_ratio=3, seq_len=self.num_patches) for _ in range(24)]
        )
        self.norm = nn.LayerNorm(self.embed_dim)
        self.feature = nn.Sequential(
            nn.Linear(self.embed_dim * self.num_patches, self.embed_dim, bias=False),
            nn.BatchNorm1d(self.embed_dim, eps=2e-5),
            nn.Linear(self.embed_dim, 512, bias=False),
            nn.BatchNorm1d(512, eps=2e-5),
        )
        bucket_flatten, num_buckets = _build_kprpe_bucket_flatten(side=self.side, ratio=1.9)
        self.num_buckets = num_buckets
        self.keypoint_linear = nn.Linear(10, num_buckets * self.num_heads * self.depth)
        self.register_buffer("_bucket_flatten", bucket_flatten, persistent=False)

        coord = torch.linspace(0.0, 1.0, self.side + 1)
        coord = (coord[:-1] + coord[1:]) / 2.0
        gx, gy = torch.meshgrid(coord, coord, indexing="ij")
        grid = torch.stack([gy, gx], dim=-1).reshape(1, self.num_patches, 1, 2)
        self.register_buffer("_patch_grid", grid, persistent=False)

    def forward(self, rgb_aligned: torch.Tensor, keypoints: torch.Tensor) -> torch.Tensor:
        batch = rgb_aligned.shape[0]
        x = self.patch_embed(rgb_aligned) + self.pos_embed
        diff = (self._patch_grid - keypoints.unsqueeze(1)).flatten(2)
        rel = self.keypoint_linear(diff).view(batch, self.num_patches, self.num_heads * self.depth, self.num_buckets)
        rel = rel.transpose(1, 2)
        per_block = torch.chunk(rel, self.depth, dim=1)
        for block, block_ctx in zip(self.blocks, per_block, strict=True):
            x = block(x, block_ctx, self._bucket_flatten)
        x = self.norm(x).reshape(batch, self.num_patches * self.embed_dim)
        return self.feature(x)
