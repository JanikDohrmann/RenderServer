"""
RenderServer versioned Blender override script.
Supports Blender 4.x and 5.x for Cycles probing, preflight validation, and rendering.
Invoked via:
  blender --background --factory-startup --disable-autoexec [scene.blend]
          --python-exit-code 1 --python render_override.py
          [--render-frame '1,3,5']
          -- --config <config.json>
"""

import argparse
import json
import os
import sys
import traceback

import bpy

GPU_PRIORITY = ["OPTIX", "CUDA", "HIP", "ONEAPI"]


def parse_args():
    argv = sys.argv
    if "--" in argv:
        script_argv = argv[argv.index("--") + 1 :]
    else:
        script_argv = []

    parser = argparse.ArgumentParser()
    parser.add_argument("--config", required=True)
    return parser.parse_args(script_argv)


def get_cycles_prefs():
    addon = bpy.context.preferences.addons.get("cycles")
    if addon is None:
        return None
    return addon.preferences


def probe_devices():
    prefs = get_cycles_prefs()
    available_backends = []
    devices = []

    if prefs is not None:
        for backend in GPU_PRIORITY:
            try:
                prefs.compute_device_type = backend
                prefs.get_devices()
                backend_devices = [
                    d for d in prefs.devices if getattr(d, "type", "").upper() == backend
                ]
                if backend_devices:
                    available_backends.append(backend)
                    for d in backend_devices:
                        devices.append(
                            {
                                "backend": backend,
                                "name": str(getattr(d, "name", backend)),
                                "isGpu": True,
                            }
                        )
            except Exception:
                continue

        # Reset to NONE after probing
        try:
            prefs.compute_device_type = "NONE"
        except Exception:
            pass

    available_backends.append("CPU")
    devices.append({"backend": "CPU", "name": "CPU", "isGpu": False})
    return available_backends, devices


def resolve_and_apply_compute_device(scene, requested_device, apply_to_scene=True):
    req = (requested_device or "Auto").strip().upper()
    available_backends, all_devices = probe_devices()
    gpu_backends = [b for b in available_backends if b != "CPU"]

    chosen_backend = None
    fallback_reason = None

    if req == "CPU":
        chosen_backend = "CPU"
    elif req == "AUTO":
        if gpu_backends:
            chosen_backend = gpu_backends[0]
        else:
            chosen_backend = "CPU"
            fallback_reason = "Kein kompatibles GPU-Backend (OPTIX/CUDA/HIP/ONEAPI) erkannt; Fallback auf CPU."
    elif req == "GPU":
        if gpu_backends:
            chosen_backend = gpu_backends[0]
        else:
            raise RuntimeError(
                "ComputeDevice 'GPU' angefordert, aber kein nutzbares GPU-Backend (OPTIX/CUDA/HIP/ONEAPI) gefunden."
            )
    elif req in GPU_PRIORITY:
        if req in gpu_backends:
            chosen_backend = req
        else:
            raise RuntimeError(
                f"Angefordertes Cycles-Backend '{req}' ist auf diesem System nicht verfügbar (verfügbar: {', '.join(available_backends)})."
            )
    else:
        raise RuntimeError(f"Unbekanntes ComputeDevice: '{requested_device}'.")

    active_device_names = []
    if apply_to_scene:
        scene.render.engine = "CYCLES"
        prefs = get_cycles_prefs()
        if chosen_backend == "CPU":
            scene.cycles.device = "CPU"
            if prefs is not None:
                try:
                    prefs.compute_device_type = "NONE"
                except Exception:
                    pass
            active_device_names = ["CPU"]
        else:
            if prefs is None:
                raise RuntimeError("Cycles-Add-on Preferences sind nicht verfügbar.")
            prefs.compute_device_type = chosen_backend
            prefs.get_devices()
            enabled_count = 0
            for d in prefs.devices:
                is_match = getattr(d, "type", "").upper() == chosen_backend
                d.use = is_match
                if is_match:
                    enabled_count += 1
                    active_device_names.append(str(getattr(d, "name", chosen_backend)))
            if enabled_count == 0:
                raise RuntimeError(
                    f"Keine aktiven Geräte für Backend '{chosen_backend}' gefunden."
                )
            scene.cycles.device = "GPU"

    return {
        "resolvedBackend": chosen_backend,
        "fallbackReason": fallback_reason,
        "activeDevices": active_device_names,
        "availableBackends": available_backends,
        "allDevices": all_devices,
    }


def disable_compositor_file_outputs(scene):
    """
    Recursively mute CompositorNodeOutputFile in both Blender 4.x (scene.node_tree)
    and Blender 5.x (scene.compositing_node_group).
    """
    muted = []
    visited = set()

    def walk_tree(tree, tree_name):
        if tree is None:
            return
        ptr = tree.as_pointer()
        if ptr in visited:
            return
        visited.add(ptr)

        nodes = getattr(tree, "nodes", None)
        if nodes is None:
            return

        for node in nodes:
            if getattr(node, "bl_idname", "") == "CompositorNodeOutputFile" or getattr(node, "type", "") == "OUTPUT_FILE":
                node.mute = True
                muted.append(f"{tree_name}/{node.name}")
            elif getattr(node, "type", "") == "GROUP" and getattr(node, "node_tree", None) is not None:
                walk_tree(node.node_tree, f"{tree_name}/{node.name}")

    # Blender 5.x compositing_node_group
    comp_group = getattr(scene, "compositing_node_group", None)
    if comp_group is not None:
        walk_tree(comp_group, "compositing_node_group")

    # Blender 4.x scene.node_tree
    if getattr(scene, "use_nodes", False):
        legacy_tree = getattr(scene, "node_tree", None)
        if legacy_tree is not None:
            walk_tree(legacy_tree, "scene.node_tree")

    return muted


def check_missing_external_assets(scene_root_dir):
    missing = []
    normalized_root = os.path.normcase(os.path.abspath(scene_root_dir)) if scene_root_dir else None

    def check_path(raw_path, kind, name):
        if not raw_path:
            return
        abs_path = os.path.abspath(bpy.path.abspath(raw_path))
        if not os.path.exists(abs_path):
            missing.append(f"[{kind}] {name}: {raw_path}")
            return
        if normalized_root:
            norm_abs = os.path.normcase(abs_path)
            root_sep = normalized_root if normalized_root.endswith(os.sep) else normalized_root + os.sep
            if not norm_abs.startswith(root_sep):
                missing.append(f"[{kind} außerhalb Szenenpaket] {name}: {raw_path}")

    for img in bpy.data.images:
        if img.source not in {"FILE", "SEQUENCE", "MOVIE"}:
            continue
        if img.packed_file is not None:
            continue
        if not img.filepath:
            continue
        check_path(img.filepath, "Image", img.name)

    for lib in bpy.data.libraries:
        if getattr(lib, "packed_file", None) is not None:
            continue
        check_path(lib.filepath, "Library", lib.name)

    for cf in getattr(bpy.data, "cache_files", []):
        check_path(cf.filepath, "Cache", cf.name)

    return missing


def apply_render_settings(scene, config):
    scene.render.engine = "CYCLES"

    output_format = (config.get("outputFormat") or "PNG").upper()
    color_depth = str(config.get("colorDepth") or ("8" if output_format == "PNG" else "16"))

    # Set output path, extension, format first, then color_depth
    if config.get("outputPrefix"):
        scene.render.filepath = config["outputPrefix"]
    scene.render.use_file_extension = True
    scene.render.image_settings.file_format = output_format
    scene.render.image_settings.color_depth = color_depth

    overrides = config.get("overrides") or {}
    if overrides.get("samples") is not None:
        scene.cycles.samples = int(overrides["samples"])
    if overrides.get("useDenoising") is not None:
        scene.cycles.use_denoising = bool(overrides["useDenoising"])
    if overrides.get("resolutionX") is not None:
        scene.render.resolution_x = int(overrides["resolutionX"])
    if overrides.get("resolutionY") is not None:
        scene.render.resolution_y = int(overrides["resolutionY"])
    if overrides.get("resolutionPercentage") is not None:
        scene.render.resolution_percentage = int(overrides["resolutionPercentage"])

    # Blender computes scaled pixel dimensions using integer truncation (// 100), not Python round().
    full_w = max(1, (int(scene.render.resolution_x) * int(scene.render.resolution_percentage)) // 100)
    full_h = max(1, (int(scene.render.resolution_y) * int(scene.render.resolution_percentage)) // 100)

    if getattr(scene.render, "use_border", False) and getattr(scene.render, "use_crop_to_border", False):
        x_min = int(full_w * float(scene.render.border_min_x))
        x_max = int(full_w * float(scene.render.border_max_x))
        y_min = int(full_h * float(scene.render.border_min_y))
        y_max = int(full_h * float(scene.render.border_max_y))
        eff_w = max(1, x_max - x_min)
        eff_h = max(1, y_max - y_min)
    else:
        eff_w = full_w
        eff_h = full_h

    return {
        "engine": scene.render.engine,
        "cyclesDevice": scene.cycles.device,
        "outputFormat": scene.render.image_settings.file_format,
        "colorDepth": scene.render.image_settings.color_depth,
        "samples": int(scene.cycles.samples),
        "useDenoising": bool(scene.cycles.use_denoising),
        "resolutionX": int(scene.render.resolution_x),
        "resolutionY": int(scene.render.resolution_y),
        "resolutionPercentage": int(scene.render.resolution_percentage),
        "effectiveWidth": eff_w,
        "effectiveHeight": eff_h,
    }


def register_preview_handler(preview_dir, output_prefix=None, output_format="PNG", max_dim=640):
    if not preview_dir:
        return

    os.makedirs(preview_dir, exist_ok=True)
    expected_ext = ".exr" if (output_format or "").upper() == "OPEN_EXR" else ".png"

    def resolve_saved_frame_path(scene, frame):
        try:
            candidate = scene.render.frame_path(frame=frame)
            if candidate and os.path.exists(candidate):
                return candidate
        except Exception:
            pass
        if output_prefix:
            parent = os.path.dirname(os.path.abspath(output_prefix))
            fallback = os.path.join(parent, f"frame_{frame:04d}{expected_ext}")
            if os.path.exists(fallback):
                return fallback
        return None

    def on_render_write(scene, depsgraph=None):
        """
        Fires directly AFTER Blender has written the rendered frame file to disk.
        Generates an 8-bit AgX/Filmic color-managed PNG preview and always prints a stdout marker
        so RenderServer can immediately upload & persist the finished frame before the next frame starts.
        """
        frame = scene.frame_current
        tmp_full = os.path.join(preview_dir, f"_tmp_{frame:04d}.png")
        final_preview = os.path.join(preview_dir, f"preview_{frame:04d}.png")
        try:
            saved_ok = False
            img_settings = scene.render.image_settings
            old_fmt = img_settings.file_format
            old_depth = img_settings.color_depth
            old_color_mode = img_settings.color_mode

            try:
                img_settings.file_format = "PNG"
                img_settings.color_depth = "8"
                img_settings.color_mode = "RGBA"

                render_result = bpy.data.images.get("Render Result")
                if render_result is not None:
                    try:
                        render_result.save_render(filepath=tmp_full, scene=scene)
                        saved_ok = os.path.exists(tmp_full) and os.path.getsize(tmp_full) > 0
                    except Exception:
                        saved_ok = False

                if not saved_ok:
                    saved_frame_path = resolve_saved_frame_path(scene, frame)
                    if saved_frame_path:
                        src_img = bpy.data.images.load(saved_frame_path, check_existing=False)
                        try:
                            src_img.save_render(filepath=tmp_full, scene=scene)
                            saved_ok = os.path.exists(tmp_full) and os.path.getsize(tmp_full) > 0
                        finally:
                            bpy.data.images.remove(src_img)
            finally:
                img_settings.file_format = old_fmt
                img_settings.color_depth = old_depth
                img_settings.color_mode = old_color_mode

            if not saved_ok:
                print(f"RenderServerPreviewError: frame={frame} error=no_preview_source", flush=True)
                return

            # Load saved 8-bit PNG, scale down if needed, and write final preview
            loaded = bpy.data.images.load(tmp_full, check_existing=False)
            try:
                w, h = loaded.size[0], loaded.size[1]
                if w > 0 and h > 0 and max(w, h) > max_dim:
                    scale = max_dim / float(max(w, h))
                    loaded.scale(max(1, int(round(w * scale))), max(1, int(round(h * scale))))
                loaded.filepath_raw = final_preview
                loaded.file_format = "PNG"
                loaded.save()
            finally:
                bpy.data.images.remove(loaded)
                if os.path.exists(tmp_full):
                    try:
                        os.remove(tmp_full)
                    except OSError:
                        pass
            print(f"RenderServerPreview: frame={frame} path='{final_preview}'", flush=True)
        except Exception as exc:
            if os.path.exists(tmp_full):
                try:
                    os.remove(tmp_full)
                except OSError:
                    pass
            print(f"RenderServerPreviewError: frame={frame} error={exc}", flush=True)

    bpy.app.handlers.render_write.append(on_render_write)


def write_json(path, data):
    if not path:
        return
    os.makedirs(os.path.dirname(os.path.abspath(path)), exist_ok=True)
    with open(path, "w", encoding="utf-8") as f:
        json.dump(data, f, indent=2)


def main():
    args = parse_args()
    with open(args.config, "r", encoding="utf-8") as f:
        config = json.load(f)

    mode = (config.get("mode") or "render").lower()
    result_path = config.get("resultPath")
    blender_version = bpy.app.version_string

    if mode == "probe":
        backends, devices = probe_devices()
        write_json(
            result_path,
            {
                "version": blender_version,
                "availableBackends": backends,
                "devices": devices,
            },
        )
        return

    scene = bpy.context.scene
    if scene is None:
        raise RuntimeError("Keine aktive Szene in der .blend-Datei gefunden.")

    muted_outputs = disable_compositor_file_outputs(scene)
    if muted_outputs:
        print(f"RenderServer: Deaktivierte Compositor File-Output-Nodes: {', '.join(muted_outputs)}", flush=True)

    device_info = resolve_and_apply_compute_device(
        scene,
        config.get("computeDevice", "Auto"),
        apply_to_scene=True,
    )
    effective = apply_render_settings(scene, config)

    if mode == "validate":
        missing_assets = check_missing_external_assets(config.get("sceneRootDir"))
        write_json(
            result_path,
            {
                "isValid": len(missing_assets) == 0,
                "version": blender_version,
                "resolvedBackend": device_info["resolvedBackend"],
                "fallbackReason": device_info["fallbackReason"],
                "activeDevices": device_info["activeDevices"],
                "effectiveSettings": effective,
                "missingAssets": missing_assets,
                "mutedCompositorOutputs": muted_outputs,
            },
        )
        return

    if mode == "render":
        preview_dir = config.get("previewDir")
        if preview_dir:
            register_preview_handler(
                preview_dir,
                output_prefix=config.get("outputPrefix"),
                output_format=config.get("outputFormat", "PNG"),
                max_dim=int(config.get("previewMaxDimension", 640)),
            )

        write_json(
            result_path,
            {
                "version": blender_version,
                "resolvedBackend": device_info["resolvedBackend"],
                "fallbackReason": device_info["fallbackReason"],
                "activeDevices": device_info["activeDevices"],
                "effectiveSettings": effective,
                "mutedCompositorOutputs": muted_outputs,
            },
        )
        print(
            f"RenderServer: Cycles gestartet | Version={blender_version} | Backend={device_info['resolvedBackend']} | Format={effective['outputFormat']} ({effective['colorDepth']}-bit) | Res={effective['effectiveWidth']}x{effective['effectiveHeight']}",
            flush=True,
        )
        return

    raise RuntimeError(f"Unbekannter Modus: '{mode}'.")


if __name__ == "__main__":
    try:
        main()
    except Exception as ex:
        print(f"RenderServerScriptError: {ex}", file=sys.stderr, flush=True)
        traceback.print_exc(file=sys.stderr)
        sys.exit(1)
