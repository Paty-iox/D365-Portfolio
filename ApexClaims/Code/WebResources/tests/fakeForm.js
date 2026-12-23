const fs = require("fs");
const path = require("path");
const vm = require("vm");

const CHOICE_LABELS = { 100000000: "Auto", 100000001: "Home", 100000002: "Commercial" };

/** Runs a form script the way the browser does and returns its window. */
function loadScript(relativePath, globals = {}) {
    const window = { ...globals };
    window.window = window;
    const file = path.join(__dirname, "..", relativePath);
    vm.runInNewContext(fs.readFileSync(file, "utf8"), window, { filename: file });
    return window;
}

/** A form context with the given column values, controls and record id. */
function createForm(values, controls = {}, id = "{00000000-0000-0000-0000-000000000001}") {
    const attributes = {};
    Object.keys(values).forEach((name) => {
        attributes[name] = {
            value: values[name],
            isDirty: false,
            getValue() { return this.value; },
            getIsDirty() { return this.isDirty; },
            getText() { return this.value === null ? null : CHOICE_LABELS[this.value]; },
            setValue: jest.fn(function (value) { this.value = value; }),
            onChange: [],
            addOnChange(handler) { this.onChange.push(handler); },
            removeOnChange(handler) { this.onChange = this.onChange.filter((added) => added !== handler); }
        };
    });

    const formContext = {
        attributes,
        data: { entity: { getId: () => id } },
        ui: { setFormNotification: jest.fn(), clearFormNotification: jest.fn() },
        getAttribute: (name) => attributes[name] || null,
        getControl: (name) => controls[name] || null
    };

    return { formContext, executionContext: { getFormContext: () => formContext } };
}

module.exports = { loadScript, createForm };
