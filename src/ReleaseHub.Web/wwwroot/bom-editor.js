// Keep the draft local. Only preview streams its contents to Blazor.
export function initialize(editor) {
    const panel = editor.closest(".import-panel");
    const gutter = panel.querySelector(".line-numbers");
    const status = panel.querySelector(".document-info [role=status]");
    const size = panel.querySelector(".document-size");
    const dropzone = panel.querySelector(".dropzone");
    let lineCount = 0;

    function update(event) {
        const count = editor.value.split("\n").length;
        if (count !== lineCount) {
            lineCount = count;
            gutter.textContent = Array.from({ length: count }, (_, i) => i + 1).join("\n");
        }
        gutter.scrollTop = editor.scrollTop;
        // Announce file and sample loads without reading the byte count on every keypress.
        status.textContent = event?.detail || "";
        const bytes = new Blob([editor.value]).size;
        size.textContent = bytes === 0 ? "No document loaded" :
            bytes < 1024 ? bytes + " B" : (bytes / 1024).toFixed(1) + " KB";
    }

    dropzone.addEventListener("dragenter", () => dropzone.classList.add("dragging"));
    for (const event of ["dragleave", "drop"]) {
        dropzone.addEventListener(event, () => dropzone.classList.remove("dragging"));
    }
    editor.addEventListener("scroll", () => { gutter.scrollTop = editor.scrollTop; });
    editor.addEventListener("input", update);
    editor.addEventListener("loaded", update);
    update();
}

export function setText(editor, value, source) {
    editor.value = value;
    editor.scrollTop = editor.scrollLeft = 0;
    editor.dispatchEvent(new CustomEvent("loaded", { detail: source }));
    editor.focus({ preventScroll: true });
    editor.scrollIntoView({ block: "nearest" });
}

// Check before requesting a stream. Empty blobs cannot cross Blazor's stream boundary.
export function hasContent(editor) {
    return editor.value.trim().length > 0;
}

export function openText(editor) {
    return new Blob([editor.value], { type: "application/json" });
}
