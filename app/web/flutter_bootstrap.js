{{flutter_js}}
{{flutter_build_config}}

// Everything comes from the PC itself. Characters that are missing in the
// bundled fonts would otherwise be fetched from Google; here they are looked
// for in a folder that does not exist, and shown as boxes.
_flutter.loader.load({
  config: {
    canvasKitBaseUrl: "canvaskit/",
    fontFallbackBaseUrl: "no-fonts/",
  },
});
