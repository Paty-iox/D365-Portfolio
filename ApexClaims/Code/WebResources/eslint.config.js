const js = require("@eslint/js");
const powerApps = require("@microsoft/eslint-plugin-power-apps");
const html = require("eslint-plugin-html");
const globals = require("globals");

module.exports = [
    js.configs.recommended,
    {
        files: ["**/*.js", "**/*.html"],
        ignores: ["tests/**", "eslint.config.js"],
        plugins: { html, "@microsoft/power-apps": powerApps },
        languageOptions: {
            sourceType: "script",
            globals: { ...globals.browser, Xrm: "readonly", atlas: "readonly" }
        },
        rules: {
            ...powerApps.configs.paCheckerHosted.rules,
            // By default these three only look at files that name the Xrm object. The form scripts work with formContext.
            "@microsoft/power-apps/avoid-dom-form": ["warn", { requireXrm: false }],
            "@microsoft/power-apps/avoid-dom-form-event": ["warn", { requireXrm: false }],
            "@microsoft/power-apps/use-utility-dialogs": ["warn", { requireXrm: false }]
        }
    },
    {
        // A page in its own frame works with its own document, not with the form's.
        files: ["**/*.html"],
        rules: { "@microsoft/power-apps/avoid-dom-form": "off", "@microsoft/power-apps/avoid-dom-form-event": "off" }
    },
    {
        files: ["tests/**", "eslint.config.js"],
        languageOptions: {
            sourceType: "commonjs",
            globals: { ...globals.node, ...globals.jest }
        }
    }
];
