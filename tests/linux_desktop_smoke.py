"""Run under xvfb-run: exercise real Tk geometry and X11 PNG clipboard."""
import io
import os
import sys
import tempfile
import time
import subprocess
from pathlib import Path
from types import SimpleNamespace

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
settings_sandbox = tempfile.TemporaryDirectory()
os.environ["XDG_CONFIG_HOME"] = settings_sandbox.name
import tkinter as tk
from PIL import Image
from linux_topdock import LinuxTopDock

root = tk.Tk()
app = LinuxTopDock(root)
def snapshot(name, widget):
    directory = os.environ.get("TOPDOCK_PREVIEW_DIR")
    if directory:
        from PIL import ImageGrab
        root.update_idletasks()
        x, y = widget.winfo_rootx(), widget.winfo_rooty()
        ImageGrab.grab(bbox=(x, y, x + widget.winfo_width(), y + widget.winfo_height())).save(
            Path(directory) / f"{name}.png")

names = ["Firefox", "Terminal", "File Manager", "Citrix Workspace", "Text Editor",
         "Settings", "Very long application name", "Calendar", "Mail", "Notes", "Files", "Browser"]
items = [SimpleNamespace(application=name, title=f"{name} window", is_vdi=False,
                         window_id=hex(i + 1)) for i, name in enumerate(names)]
listed = []
active = None
app.window_service.list_windows = lambda: listed
app.window_service.active_window_id = lambda: active
app.pinned = True
root.update()
app._refresh_windows(schedule=False)
root.update()
empty_width = app.width
listed = items[:1]
active = items[0].window_id
app._refresh_windows(schedule=False)
root.update()
assert len(app.card_slots) == 1 and app.track.winfo_ismapped()
listed = items[:5]
app._refresh_windows(schedule=False)
root.update()
assert app.width > empty_width and app.track.winfo_ismapped()
snapshot("dock", root)
listed = items[:]
app._refresh_windows(schedule=False)
root.update()
assert app.window_canvas.xview()[1] - app.window_canvas.xview()[0] < 1 and app.width <= root.winfo_screenwidth() - 48
snapshot("crowded", root)
app.window_canvas.xview_moveto(0.3)
before = app.window_canvas.xview()
cards = list(app.card_slots)
listed = list(reversed(items))
app._refresh_windows(schedule=False)
root.update()
assert app.window_canvas.xview() == before and app.card_slots == cards and app.windows == items
active = items[-1].window_id
app._refresh_windows(schedule=False)
root.update()
assert app.window_canvas.xview()[1] > 0.999
app.card_slots[-1][1].focus_force()
app.card_slots[-1][1].event_generate("<Left>")
root.update()
assert root.focus_get() == app.card_slots[-2][1]
print("PASS content sizing, stable window order, scrolling, active reveal and keyboard focus")
# Two offset X11 outputs, including a gap in the virtual desktop.
original_monitors = app.monitors
app.monitors = [(0, 0, 1024, 768), (1024, 200, 896, 800)]
app.monitor = app._monitor_at(1050, 230)
app._place(1900, 980)
assert (app.x, app.shown_y, app.width) == (1072, 905, 848)
assert app._popup_position(500, 350) == "+1420+547"
app.hide(force=True)
root.update()
assert not root.winfo_ismapped()
app.pinned = False
app.edge_reveal_mode = "immediate"
from unittest.mock import patch
with patch.object(root, "winfo_pointerxy", return_value=(500, 0)):
    app._track_pointer()
assert not app.is_shown
with patch.object(root, "winfo_pointerxy", return_value=(1100, 200)):
    app._track_pointer()
root.update()
assert app.is_shown and (root.winfo_x(), root.winfo_y()) == (1072, 905)
app.monitors = original_monitors
app.monitor = app.monitors[0]
app._place(0, 0)
app._set_geometry(0)
app.pinned = True
print("PASS offset monitor bounds, popup placement, unobstructed hide and monitor-local reveal")
# A hidden dock must deliver an immediate top-edge click to the application beneath it.
target_window = tk.Toplevel(root)
target_window.overrideredirect(True)
target_window.geometry("120x40+0+0")
clicks = []
target_window.bind("<Button-1>", lambda _: clicks.append(True))
app.hide(force=True)
app.edge_reveal_mode = "delayed"
root.update()
subprocess.run(["xdotool", "mousemove", "10", "1", "click", "1"], check=True)
root.update()
assert clicks and not app.is_shown
target_window.destroy()
app.reveal()
root.update()
app.capture_busy = True
app.is_shown = False
app.reveal()
assert not app.is_shown
app.capture_busy = False
app.edge_reveal_mode = "delayed"
app.show_settings()
root.update()
assert any(isinstance(w, tk.Label) and "Aditya Rathee" in w.cget("text") for w in app.settings_window.winfo_children())
snapshot("settings", app.settings_window)
app.settings_window.destroy()
app.settings_window = None
assert not app.show_window_search and not app.search_button.master.winfo_manager()
assert app._open_search() is None and not app.search_open
app._set_search_visibility(True)
assert app.search_button.master.winfo_manager() == "pack"
app._open_search()
app.search_input.set("citrix")
assert len(app.windows) == 1 and app.windows[0].application == "Citrix Workspace"
app._set_search_visibility(False)
assert not app.search_open and not app.search_query and len(app.windows) == len(items)
root.update()
source = app.paste_button
target = app.auto_button
app._quick_drag_start("paste", SimpleNamespace(x_root=source.winfo_rootx(), y_root=source.winfo_rooty()))
app._quick_drag_end("paste", SimpleNamespace(
    x_root=target.winfo_rootx() + target.winfo_width() - 2,
    y_root=target.winfo_rooty() + target.winfo_height() // 2))
assert app.quick_order.index("paste") > app.quick_order.index("auto")
app._toggle_quick_action("shot", SimpleNamespace(get=lambda: False))
assert "shot" in app.quick_hidden and not app.shot_button.master.winfo_manager()
assert app._load_ui_settings()["quick_order"] == app.quick_order
assert "shot" in app._load_ui_settings()["quick_hidden"]
app._toggle_quick_action("shot", SimpleNamespace(get=lambda: True))
print("PASS draggable quick-button order and visibility preferences")
root.clipboard_clear()
root.clipboard_append("function example() {\n  return true;\n}")
app.show_clipboard_preview()
root.update()
assert app.clipboard_window is not None and app.clipboard_window.winfo_exists()
snapshot("clipboard", app.clipboard_window)
app.clipboard_window.destroy()
app.clipboard_window = None
def pointer_action(widget, dx=0, dy=0):
    x = widget.winfo_rootx() + widget.winfo_width() // 2
    y = widget.winfo_rooty() + widget.winfo_height() // 2
    for args in (("mousemove", x, y), ("mousedown", 1), ("mousemove", x+dx, y+dy), ("mouseup", 1)):
        subprocess.run(["xdotool", *map(str, args)], check=True)
        root.update()

pointer_action(app.logo, 0, 14)
assert not app.collapsed
pointer_action(app.logo)
root.update()
assert app.collapsed and root.winfo_width() == 60
snapshot("collapsed", root)
pointer_action(app.circle, 0, 12)
assert app.collapsed
pointer_action(app.circle)
root.update()
assert not app.collapsed and root.winfo_width() == app.width
print("PASS optional search, clipboard preview and circle collapse/restore")
app._set_geometry(0)
root.update()
from linux_screenshot_service import LinuxScreenshotService
service = LinuxScreenshotService(screenshotter=lambda region: Image.new("RGB", (region[2], region[3]), "#a855f7"))
result = service.capture_to_clipboard((10, 20, 80, 40))
assert result.success, result.message
data = subprocess.check_output(["xclip", "-selection", "clipboard", "-t", "image/png", "-o"], timeout=5)
im = Image.open(io.BytesIO(data))
assert im.size == (80, 40)
assert im.getpixel((0, 0)) == (168, 85, 247)
print("PASS PNG clipboard readback, dimensions and pixels")
app.show_clipboard_preview()
root.update()
assert any(isinstance(widget, tk.Canvas) for widget in app.clipboard_window.winfo_children())
app.clipboard_window.destroy()
app.clipboard_window = None
print("PASS PNG clipboard image preview")
result = LinuxScreenshotService().capture_to_clipboard((20, 20, 100, 50))
assert result.success, result.message
data = subprocess.check_output(["xclip", "-selection", "clipboard", "-t", "image/png", "-o"], timeout=5)
assert Image.open(io.BytesIO(data)).size == (100, 50)
print("PASS real X11 region screenshot")
if root.winfo_screenwidth() >= 3840 and root.winfo_screenheight() >= 2160:
    result = LinuxScreenshotService().capture_to_clipboard((0, 0, 3840, 2160))
    assert result.success, result.message
    data = subprocess.check_output(["xclip", "-selection", "clipboard", "-t", "image/png", "-o"], timeout=10)
    assert Image.open(io.BytesIO(data)).size == (3840, 2160)
    print("PASS native 4K capture and lossless PNG clipboard readback: 3840 x 2160")
app._show_screenshot_selector()
root.update()
canvas = next(w for w in app.screenshot_window.winfo_children() if isinstance(w, tk.Canvas))
canvas.event_generate("<ButtonPress-1>", x=160, y=120)
canvas.event_generate("<B1-Motion>", x=680, y=410)
snapshot("screenshot-selection", app.screenshot_window)
app._cancel_screenshot_selection()
# Exercise the actual AUTO button on an X server with no compositing manager.
from PIL import ImageGrab
underlay = tk.Toplevel(root)
underlay.overrideredirect(True)
underlay.configure(bg="#338855")
underlay.geometry("160x130+140+130")
underlay.update()
app.pinned = True
app.auto_button.invoke()
deadline = time.monotonic() + 5
while app.clicker.selection_window is None and time.monotonic() < deadline:
    root.update()
    time.sleep(0.01)
assert app.clicker.selection_window is not None
root.update()
app._toggle_dock()
assert not root.winfo_ismapped()
assert ImageGrab.grab().getpixel((180, 160))[:3] == (51, 136, 85)
app.clicker.canvas.event_generate("<ButtonPress-1>", x=160, y=140)
app.clicker.canvas.event_generate("<B1-Motion>", x=270, y=220)
snapshot("auto-selection", app.clicker.selection_window)
with patch.object(app.clicker, "ensure_runtime"):
    app.clicker.canvas.event_generate("<ButtonRelease-1>", x=270, y=220)
root.update()
assert app.clicker.selection_coords == (160, 140, 270, 220)
assert root.winfo_ismapped() and app.clicker.status_window is None
app.select_click_area()
root.after(210, root.quit)
root.mainloop()
assert app.clicker.selection_window and not root.winfo_ismapped()
root.update()
subprocess.run(["xdotool", "key", "Escape"], check=True)
root.update()
assert app.clicker.selection_window is None and root.winfo_ismapped()
assert app.clicker.selection_coords == (160, 140, 270, 220)
underlay.destroy()
print("PASS AUTO preserves desktop pixels without compositing, confirms, reselects and cancels cleanly")
app.exit()
settings_sandbox.cleanup()
