"""Offline validation of all authored V5 atlases, mirroring runtime acceptance.
Requires Pillow and numpy; run from any working directory.
"""
from pathlib import Path
import hashlib
import json
import numpy as np
from PIL import Image

ASSETS = Path(__file__).resolve().parents[1] / "plugins/firefly-pet/bin/assets"
SKINS = ("classic", "casual", "military")
ACTIONS = ("idle", "think", "read", "type", "wave", "approval", "fail", "pat",
           "rest", "play", "subagent", "celebrate", "jump", "run-right", "run-left")
LIFE = ("sam", "snack", "rehearse")
FINITE = {"wave", "fail", "pat", "play", "subagent", "celebrate", "jump", *LIFE}
W, H = 192, 208

def frames(image, i):
    return [image.crop((j % 8 * W, (i*6+j//8)*H,
                        (j % 8+1)*W, (i*6+j//8+1)*H)) for j in range(48)]

def pbgra(im):
    a = np.asarray(im, dtype=np.uint16)
    out = np.empty(a.shape, dtype=np.uint8)
    out[..., :3] = ((a[..., [2, 1, 0]] * a[..., 3:4] + 127) // 255)
    out[..., 3] = a[..., 3]
    return out

def test_track(skin, action, ims, neutral):
    values = [pbgra(im) for im in ims]
    for i, v in enumerate(values):
        assert (np.sum(v[16:H:16, :, 3] >= 64, axis=1) >= 8).any(), (skin, action, i, "blank")
    hashes = {hashlib.sha256(v.tobytes()).digest() for v in values}
    assert len(hashes) >= 40, (skin, action, len(hashes))
    if (action in ACTIONS or action in LIFE) and not action.startswith("run"):
        assert np.array_equal(values[0], neutral), (skin, action, "start mismatch")
    if action in FINITE:
        assert np.array_equal(values[-1], neutral), (skin, action, "end mismatch")
    report = {"frames": len(ims), "unique_pbgra": len(hashes)}
    if action == "jump":
        ground = np.where(neutral[:, :, 3] >= 64)[0].max()
        floor = [np.where(v[:, :, 3] >= 64)[0].max() for v in values]
        assert min(floor) >= ground - 32 and max(floor) <= ground+4 and min(floor) <= ground-3, (skin, floor)
        report["peak_lift_px"] = int(ground - min(floor))
    return report

def load(skin, group):
    im = Image.open(ASSETS / f"firefly-{skin}-motion48-{group}.png")
    assert im.size == (1536,3744) and im.mode == "RGBA", (skin, group, im.size, im.mode)
    return im

def main():
    results = {}
    for skin in SKINS:
        base = Image.open(ASSETS / f"firefly-{skin}.png").convert("RGBA")
        neutral = pbgra(base.crop((0, 15*H, W, 16*H)))
        assert np.array_equal(pbgra(base.crop((0, 0, W, H))), neutral), (skin, "base idle neutral differs")
        tracks = {}
        for group in range(5):
            sheet = load(skin, group)
            for i, action in enumerate(ACTIONS[group*3:group*3+3]):
                tracks[action] = test_track(skin, action, frames(sheet, i), neutral)
        sheet = load(skin, "extra")
        for i, action in enumerate(("seat", "moment-0", "moment-1")):
            if i and skin != "classic":
                assert all(im.getchannel("A").getbbox() is None for im in frames(sheet, i))
            else:
                tracks[action] = test_track(skin, action, frames(sheet, i), neutral)
        for g, names in enumerate((("sam",), ("snack", "rehearse"))):
            life = Image.open(ASSETS / f"firefly-{skin}-life48-{g}.png")
            assert life.size == (1536, H*6*len(names)) and life.mode == "RGBA", (skin, g, life.size, life.mode)
            for i, action in enumerate(names):
                tracks[action] = test_track(skin, action, frames(life, i), neutral)
        results[skin] = tracks
    assert sum(len(v) for v in results.values()) == 59
    print(json.dumps(results, indent=2))

if __name__ == "__main__":
    main()
