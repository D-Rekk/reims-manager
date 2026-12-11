// Run by osascript in the logged-in guest; no GUI clicks or downloaded tools.
ObjC.import('AppKit');
ObjC.bindFunction('CGDisplayCopyAllDisplayModes', ['void *', ['unsigned int', 'void *']]);
ObjC.bindFunction('CGDisplayCopyDisplayMode', ['void *', ['unsigned int']]);
ObjC.bindFunction('CFArrayGetCount', ['long', ['void *']]);
ObjC.bindFunction('CFArrayGetValueAtIndex', ['void *', ['void *', 'long']]);
ObjC.bindFunction('CGDisplayModeGetWidth', ['unsigned long', ['void *']]);
ObjC.bindFunction('CGDisplayModeGetHeight', ['unsigned long', ['void *']]);
ObjC.bindFunction('CGDisplayModeGetPixelWidth', ['unsigned long', ['void *']]);
ObjC.bindFunction('CGDisplayModeGetPixelHeight', ['unsigned long', ['void *']]);
ObjC.bindFunction('CGDisplayModeIsUsableForDesktopGUI', ['bool', ['void *']]);
ObjC.bindFunction('CGBeginDisplayConfiguration', ['int', ['void **']]);
ObjC.bindFunction('CGConfigureDisplayWithDisplayMode', ['int', ['void *', 'unsigned int', 'void *', 'void *']]);
ObjC.bindFunction('CGCompleteDisplayConfiguration', ['int', ['void *', 'unsigned int']]);
ObjC.bindFunction('CGCancelDisplayConfiguration', ['int', ['void *']]);
ObjC.bindFunction('CFRelease', ['void', ['void *']]);

function describeMode(mode) {
    var ptW = Number($.CGDisplayModeGetWidth(mode));
    var ptH = Number($.CGDisplayModeGetHeight(mode));
    var pxW = Number($.CGDisplayModeGetPixelWidth(mode));
    var pxH = Number($.CGDisplayModeGetPixelHeight(mode));
    return {
        width: ptW,
        height: ptH,
        pixel_width: pxW,
        pixel_height: pxH,
        hi_dpi: pxW > ptW || pxH > ptH,
        usable: Boolean($.CGDisplayModeIsUsableForDesktopGUI(mode))
    };
}

function listModes(display, includeLowRes) {
    var opts = null;
    if (includeLowRes) {
        opts = $.NSMutableDictionary.alloc.init;
        opts.setObjectForKey($.NSNumber.numberWithBool(true), $.kCGDisplayShowDuplicateLowResolutionModes);
    }
    var modes = $.CGDisplayCopyAllDisplayModes(display, opts);
    if (!modes) return [];
    var items = [];
    var n = $.CFArrayGetCount(modes);
    for (var i = 0; i < n; i++) {
        var m = $.CFArrayGetValueAtIndex(modes, i);
        items.push({ ref: m, info: describeMode(m) });
    }
    return { arrayRef: modes, items: items };
}

function pickMode(display, wantW, wantH) {
    var def = listModes(display, false);
    var items = def.items || [];
    function best(candidates) {
        if (!candidates.length) return null;
        candidates.sort(function (a, b) {
            if (a.info.usable !== b.info.usable) return a.info.usable ? -1 : 1;
            if (a.info.hi_dpi !== b.info.hi_dpi) return a.info.hi_dpi ? -1 : 1;
            return 0;
        });
        return candidates[0];
    }

    // 1. Exact pixel match from default desktop modes (prefers usable HiDPI)
    var m = best(items.filter(function (x) { return x.info.pixel_width === wantW && x.info.pixel_height === wantH; }));
    if (m) return { arrayRef: def.arrayRef, picked: m };

    // 2. Exact HiDPI logical point match (e.g. "looks like 1440x810")
    m = best(items.filter(function (x) { return x.info.width === wantW && x.info.height === wantH; }));
    if (m) return { arrayRef: def.arrayRef, picked: m };

    // 3. Exact pixel match including duplicate 1x low-res modes
    var all = listModes(display, true);
    var allItems = all.items || [];
    m = best(allItems.filter(function (x) { return x.info.pixel_width === wantW && x.info.pixel_height === wantH; }));
    if (m) {
        if (def.arrayRef) $.CFRelease(def.arrayRef);
        return { arrayRef: all.arrayRef, picked: m };
    }

    // 4. Closest usable mode (same orientation, minimal pixel delta, HiDPI preferred)
    var wantPortrait = wantH > wantW;
    var usablePool = allItems.filter(function (x) {
        return x.info.usable && ((x.info.pixel_height > x.info.pixel_width) === wantPortrait);
    });
    if (!usablePool.length) usablePool = allItems.filter(function (x) { return x.info.usable; });
    if (!usablePool.length) usablePool = allItems;
    if (usablePool.length) {
        usablePool.sort(function (a, b) {
            var da = Math.abs(a.info.pixel_width - wantW) + Math.abs(a.info.pixel_height - wantH);
            var db = Math.abs(b.info.pixel_width - wantW) + Math.abs(b.info.pixel_height - wantH);
            if (da !== db) return da - db;
            if (a.info.hi_dpi !== b.info.hi_dpi) return a.info.hi_dpi ? -1 : 1;
            return 0;
        });
        if (def.arrayRef) $.CFRelease(def.arrayRef);
        return { arrayRef: all.arrayRef, picked: usablePool[0] };
    }

    if (all.arrayRef) $.CFRelease(all.arrayRef);
    if (def.arrayRef) $.CFRelease(def.arrayRef);
    return null;
}

function run(args) {
    var display = $.CGMainDisplayID();
    if (args.length === 1 && args[0] === '--list') {
        var current = $.CGDisplayCopyDisplayMode(display);
        var curInfo = describeMode(current);
        $.CFRelease(current);
        var all = listModes(display, true);
        var seen = {};
        var unique = [];
        (all.items || []).forEach(function (x) {
            if (!x.info.usable) return;
            var k = x.info.pixel_width + 'x' + x.info.pixel_height + ':' + (x.info.hi_dpi ? '1' : '0');
            if (!seen[k]) { seen[k] = true; unique.push(x.info); }
        });
        if (all.arrayRef) $.CFRelease(all.arrayRef);
        return JSON.stringify({ current: curInfo, modes: unique });
    }

    if (args.length !== 1 || !/^\d{3,4}x\d{3,4}$/.test(args[0])) throw Error('Choose a supported display mode');
    var wanted = args[0].split('x').map(Number);
    if (wanted[0] < 640 || wanted[0] > 7680 || wanted[1] < 480 || wanted[1] > 4320) throw Error('Choose a supported display mode');

    var found = pickMode(display, wanted[0], wanted[1]);
    if (!found || !found.picked) throw Error('The guest does not offer this mode');
    var selected = found.picked.ref;
    var expected = found.picked.info;

    var configuration = Ref();
    var result = Number($.CGBeginDisplayConfiguration(configuration));
    if (result !== 0) { if (found.arrayRef) $.CFRelease(found.arrayRef); throw Error('Cannot begin display configuration: ' + result); }
    result = Number($.CGConfigureDisplayWithDisplayMode(configuration[0], display, selected, null));
    if (found.arrayRef) $.CFRelease(found.arrayRef);
    if (result !== 0) { $.CGCancelDisplayConfiguration(configuration[0]); throw Error('Cannot configure display: ' + result); }
    // A direct CGDisplaySetDisplayMode change ends when osascript exits.
    result = Number($.CGCompleteDisplayConfiguration(configuration[0], $.kCGConfigurePermanently));
    if (result !== 0) throw Error('macOS refused the display mode: ' + result);

    var current = $.CGDisplayCopyDisplayMode(display);
    var actual = describeMode(current);
    $.CFRelease(current);
    if (actual.pixel_width !== expected.pixel_width || actual.pixel_height !== expected.pixel_height) {
        throw Error('macOS has not applied the display mode');
    }
    return JSON.stringify({
        display_applied: actual.pixel_width + 'x' + actual.pixel_height,
        requested: args[0],
        point_size: actual.width + 'x' + actual.height,
        hi_dpi: actual.hi_dpi
    });
}
