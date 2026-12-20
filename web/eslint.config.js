import js from '@eslint/js'
import tseslint from 'typescript-eslint'
import pluginVue from 'eslint-plugin-vue'

export default [
  { ignores: ['dist/**', 'node_modules/**', 'test-results/**', 'playwright-report/**'] },
  js.configs.recommended,
  ...tseslint.configs.recommended,
  ...pluginVue.configs['flat/recommended'],
  {
    files: ['src/**/*.{ts,vue}'],
    rules: {
      // Money is a decimal string end to end (T7/T8): never float it.
      // T9: Number(...) conversion is banned everywhere except the
      // single sanctioned chartNumbers.ts (override below) so chart
      // geometry is the only place a DecimalString becomes a number.
      'no-restricted-syntax': [
        'error',
        {
          selector: "CallExpression[callee.name='parseFloat']",
          message: 'parseFloat is banned in web/src: money stays a DecimalString.',
        },
        {
          selector: "CallExpression[callee.name='Number']",
          message:
            'Number() is banned outside src/lib/chartNumbers.ts: use decimalToChartNumber for chart geometry only.',
        },
      ],
      'vue/multi-word-component-names': 'off',
      // Prettier owns formatting; ESLint owns correctness.
      'vue/max-attributes-per-line': 'off',
      'vue/html-self-closing': 'off',
      'vue/singleline-html-element-content-newline': 'off',
      'vue/multiline-html-element-content-newline': 'off',
      'vue/html-indent': 'off',
      'vue/html-closing-bracket-newline': 'off',
      'vue/first-attribute-linebreak': 'off',
    },
  },
  {
    // The one sanctioned conversion point (T9 design §4). parseFloat
    // stays banned even here.
    files: ['src/lib/chartNumbers.ts'],
    rules: {
      'no-restricted-syntax': [
        'error',
        {
          selector: "CallExpression[callee.name='parseFloat']",
          message: 'parseFloat is banned in web/src: money stays a DecimalString.',
        },
      ],
    },
  },
  {
    files: ['**/*.vue'],
    languageOptions: { parserOptions: { parser: tseslint.parser } },
  },
]
