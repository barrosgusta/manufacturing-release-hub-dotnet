export function setText(editor, value) {
    editor.value = value;
}

export function openText(editor) {
    return new Blob([editor.value], { type: "application/json" });
}
