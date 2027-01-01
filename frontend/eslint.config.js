import js from '@eslint/js'
import globals from 'globals'
import reactHooks from 'eslint-plugin-react-hooks'
import reactRefresh from 'eslint-plugin-react-refresh'
import tseslint from 'typescript-eslint'
import { defineConfig, globalIgnores } from 'eslint/config'

const FS_READ_MESSAGE =
  'A test may not read repo source or project files to pattern-match them: it runs nothing, and it fails only when someone deliberately edits the file it reads. Test the runtime consequence instead (see docs/development/getting-started.md#what-a-test-may-assert).'

const WIDGET_READ_MESSAGE =
  'A dashboard widget reads and acts through the widget host (features/widget-sdk/react). A reader the host does not serve is a hook of its own feature (docs/development/frontend.md#the-widget-host).'

const SDK_DIRECTION_MESSAGE =
  'Wrong direction: contract <- host <- react <- dashboard widgets, and contract <- frame (docs/development/frontend.md#the-widget-host).'

const SDK_RUNTIME_MESSAGE =
  'The runtime is bundled alone into /widget-sdk.js: it imports its own files, and only types from contract/ and frame/messages.'

const NEAR_WHITE = '/^#(fff|ffffff|fafafa|f5f5f5|f8f9fa|f5f7fa|f0f0f0|eeeeee|eee)$/i'

const NEAR_WHITE_MESSAGE =
  'Hard-coded near-white background: invisible in dark mode. Use a `theme.vars.palette.*` token, or add an eslint-disable naming the reason it must stay white in both schemes.'

const WHITE_INK = String.raw`/^(white|common\.white|#fff(fff)?|rgba?\(255[, ]+255[, ]+255\b.*)$/i`

const WHITE_INK_MESSAGE =
  'White ink: a tone or primary `main` fill is a light pastel in dark, so white on it is about 2.3:1. Use the fill\'s `<tone>.contrastText`; or, for ink over a picture or a switch knob, add an eslint-disable naming why white is right in both schemes.'

const schemeAwareColourSelectors = [
  {
    selector: "MemberExpression[property.name='palette']:not([object.property.name='vars'])",
    message:
      'Frozen palette: `theme.palette.*` is pinned to the light scheme under cssVariables, so it does not flip with data-theme. Use `theme.vars.palette.*`.',
  },
  {
    selector: `Property[key.name=/^(bgcolor|backgroundColor|background)$/][value.value=${NEAR_WHITE}]`,
    message: NEAR_WHITE_MESSAGE,
  },
  {
    selector: `Property[key.value=/^(bgcolor|backgroundColor|background|background-color)$/][value.value=${NEAR_WHITE}]`,
    message: NEAR_WHITE_MESSAGE,
  },
  {
    selector: `:matches(Property[key.name='color'], Property[key.value='color']) :matches(Literal[value=${WHITE_INK}], TemplateElement[value.cooked=${WHITE_INK}], MemberExpression[property.name='white'][object.property.name='common'])`,
    message: WHITE_INK_MESSAGE,
  },
]

const TYPOGRAPHY_COLOUR_MESSAGE =
  'Typography `color` takes only primary, secondary, info, successText, errorText, warningText, textPrimary, textSecondary, textDisabled or inherit; any other value is ignored by MUI 9. Use the named form (text.secondary -> textSecondary). success, error and warning are fills that miss 4.5:1 as text, so use successText, errorText and warningText; or use sx={{ color: ... }}.'

const NAMED_TYPOGRAPHY_COLOUR =
  '/^(?!(primary|secondary|info|successText|errorText|warningText|textPrimary|textSecondary|textDisabled|inherit)$)/'
const TYPOGRAPHY_COLOUR_ATTR = "JSXOpeningElement[name.name='Typography'] > JSXAttribute[name.name='color']"
const TYPOGRAPHY_SLOT_PROP =
  "JSXOpeningElement[name.name=/^(ListItemText|CardHeader)$/] > JSXAttribute[name.name=/^(slotProps|primaryTypographyProps|secondaryTypographyProps|titleTypographyProps|subheaderTypographyProps)$/] Property[key.name='color']"

const typographyColourSelectors = [
  `${TYPOGRAPHY_COLOUR_ATTR} > Literal[value=${NAMED_TYPOGRAPHY_COLOUR}]`,
  `${TYPOGRAPHY_COLOUR_ATTR} > JSXExpressionContainer > Literal[value=${NAMED_TYPOGRAPHY_COLOUR}]`,
  `${TYPOGRAPHY_COLOUR_ATTR} ConditionalExpression > Literal.consequent[value=${NAMED_TYPOGRAPHY_COLOUR}]`,
  `${TYPOGRAPHY_COLOUR_ATTR} ConditionalExpression > Literal.alternate[value=${NAMED_TYPOGRAPHY_COLOUR}]`,
  `${TYPOGRAPHY_COLOUR_ATTR} LogicalExpression > Literal[value=${NAMED_TYPOGRAPHY_COLOUR}]`,
  `${TYPOGRAPHY_COLOUR_ATTR} TemplateLiteral`,
  `${TYPOGRAPHY_SLOT_PROP} > Literal[value=${NAMED_TYPOGRAPHY_COLOUR}]`,
  `${TYPOGRAPHY_SLOT_PROP} > TemplateLiteral`,
].map((selector) => ({ selector, message: TYPOGRAPHY_COLOUR_MESSAGE }))

const COLOUR_LITERAL = String.raw`/#[0-9a-fA-F]{3,8}\b|\b(rgba?|hsla?|color-mix)\s*\(/`

const COLOUR_LITERAL_MESSAGE =
  'Hard-coded colour: it looks right in one scheme and is unreadable in the other, and no render assertion sees it. Use a `theme.vars.palette.*` token.'

const THEME_TOKEN_ONLY_SURFACES = [
  'src/components/FavouriteStar.tsx',
  'src/features/dashboard/components/ContainerNode.tsx',
  'src/features/dashboard/components/DashboardCanvas.tsx',
  'src/features/dashboard/components/WidgetSlot.tsx',
  'src/features/devices/basic/BasicDeviceActivityCard.tsx',
  'src/features/devices/basic/BasicDeviceControlCard.tsx',
  'src/features/devices/basic/BasicDeviceDrawer.tsx',
  'src/features/devices/basic/BasicDeviceHistoryCard.tsx',
  'src/features/energy/BasicEnergyOverview.tsx',
  'src/features/home/CameraTileBackdrop.tsx',
  'src/features/home/DeviceTile.tsx',
  'src/features/home/HomeSummaryStrip.tsx',
  'src/features/home/HomeView.tsx',
  'src/features/home/QuickScenes.tsx',
  'src/features/home/RoomSection.tsx',
  'src/features/automations/BasicAutomationsPage.tsx',
]

const colourLiteralSelectors = [
  { selector: `Literal[value=${COLOUR_LITERAL}]`, message: COLOUR_LITERAL_MESSAGE },
  { selector: `TemplateElement[value.raw=${COLOUR_LITERAL}]`, message: COLOUR_LITERAL_MESSAGE },
]

const radiusLiteralSelectors = [
  {
    selector: "Property[key.name='borderRadius'] > Literal[raw=/^[1-9]/]",
    message: 'Numeric borderRadius: pass a `theme.reeve.radius.*` token (docs/development/design-tokens.md).',
  },
]

const rawHtmlSinkSelectors = [
  {
    selector: "JSXAttribute[name.name='dangerouslySetInnerHTML']",
    message:
      'XSS sink: dangerouslySetInnerHTML on a surface rendering user-supplied config. Render as text, or escape/sanitize and add an eslint-disable with a justification.',
  },
  {
    selector: "AssignmentExpression[left.type='MemberExpression'][left.property.name='innerHTML']",
    message: 'XSS sink: assigning innerHTML. Use textContent, or escape/sanitize the value.',
  },
  {
    selector: "AssignmentExpression[left.type='MemberExpression'][left.property.name='outerHTML']",
    message: 'XSS sink: assigning outerHTML. Use safe DOM APIs or sanitize.',
  },
  {
    selector: "CallExpression[callee.type='MemberExpression'][callee.property.name='insertAdjacentHTML']",
    message: 'XSS sink: insertAdjacentHTML. Use safe DOM APIs or sanitize.',
  },
]

const PERCENT_TEXT_MESSAGE =
  "Hand-built percentage text: use formatNumber(value, 'percent') from lib/formatNumber so every surface rounds and spaces it the same way."
const PERCENT_QUASI = String.raw`/^[\s\u00a0]*%/`
const PERCENT_TEXT_SCOPES = [
  'JSXAttribute[name.name=/^(label|aria-label|title|valueLabelFormat|primary|secondary|helperText|placeholder)$/]',
  'Property[key.name=/^(label|text|title|caption|tooltip|ariaLabel|description)$/]',
]
const PERCENT_JSX_CHILD = 'JSXElement > JSXExpressionContainer'
const percentTextSelectors = [
  ...PERCENT_TEXT_SCOPES.map((scope) => `${scope} TemplateElement[value.raw=${PERCENT_QUASI}]`),
  ...['', ' > :matches(ConditionalExpression, LogicalExpression)'].map(
    (path) => `${PERCENT_JSX_CHILD}${path} > TemplateLiteral > TemplateElement[value.raw=${PERCENT_QUASI}]`,
  ),
  `JSXExpressionContainer + JSXText[value=${PERCENT_QUASI}]`,
].map((selector) => ({ selector, message: PERCENT_TEXT_MESSAGE }))

const widgetImportRestrictions = [
  {
    regex: String.raw`(^|/)lib/(api|http|queryClient|queryKeys|fetchExternal)(\.ts)?$`,
    message: WIDGET_READ_MESSAGE,
  },
  {
    regex: '^@tanstack/react-query($|/)',
    message: WIDGET_READ_MESSAGE,
  },
  {
    regex: String.raw`(^|/)devices/(joinedDeviceRead|typedDevicesQuery|commandTarget|useSensorSilence|critical/[^/]+)(\.ts)?$`,
    message: WIDGET_READ_MESSAGE,
  },
  {
    regex: String.raw`(^|/)(helpers/helperRealtime|home/useHomeTimeZone)(\.ts)?$`,
    message: WIDGET_READ_MESSAGE,
  },
  {
    regex: String.raw`^@microsoft/signalr($|/)|(^|/)lib/hubConnection(\.ts)?$`,
    message: WIDGET_READ_MESSAGE,
  },
  {
    regex: String.raw`(^|/)realtime/(useDataHub|followChanges)(\.ts)?$`,
    allowTypeImports: true,
    message: WIDGET_READ_MESSAGE,
  },
]

const sdkLayerRestriction = (layers) => ({
  regex: String.raw`(^(\.\./)+(widget-sdk/)?(${layers})(/|$))|(^|/)dashboard/`,
  message: SDK_DIRECTION_MESSAGE,
})

const sdkLayer = (layer, forbidden) => ({
  files: [`src/features/widget-sdk/${layer}/**/*.{ts,tsx}`],
  ignores: ['src/**/*.test.{ts,tsx}', 'src/**/*.spec.{ts,tsx}'],
  rules: {
    '@typescript-eslint/no-restricted-imports': ['error', { patterns: [sdkLayerRestriction(forbidden)] }],
  },
})

export default defineConfig([
  globalIgnores(['dist', 'coverage']),
  {
    files: ['**/*.{ts,tsx}'],
    extends: [
      js.configs.recommended,
      tseslint.configs.recommended,
      reactHooks.configs.flat.recommended,
      reactRefresh.configs.vite,
    ],
    languageOptions: {
      ecmaVersion: 2020,
      globals: globals.browser,
    },
    rules: {
      'no-empty': ['error', { allowEmptyCatch: true }],
    },
  },
  {
    files: ['src/**/*.{ts,tsx}'],
    ignores: ['src/**/*.test.{ts,tsx}', 'src/**/*.spec.{ts,tsx}', 'src/test/**'],
    languageOptions: {
      parserOptions: {
        projectService: true,
        tsconfigRootDir: import.meta.dirname,
      },
    },
    rules: {
      '@typescript-eslint/no-floating-promises': [
        'error',
        {
          allowForKnownSafeCalls: [
            { from: 'package', package: '@tanstack/query-core', name: 'invalidateQueries' },
            { from: 'package', package: 'react-router', name: 'NavigateFunction' },
          ],
        },
      ],
    },
  },
  {
    files: ['src/**/*.{ts,tsx}'],
    ignores: [
      'src/lib/theme.ts',
      'src/lib/brandTokens.ts',
      'src/**/*.test.{ts,tsx}',
      'src/**/*.spec.{ts,tsx}',
      'src/**/fixtures/**',
      'src/**/__artifacts__/**',
    ],
    rules: {
      'no-restricted-syntax': ['error', ...schemeAwareColourSelectors, ...typographyColourSelectors, ...percentTextSelectors],
    },
  },
  {
    files: ['src/features/dashboard/**/*.{ts,tsx}'],
    ignores: ['src/**/*.test.{ts,tsx}', 'src/**/*.spec.{ts,tsx}'],
    rules: {
      'no-restricted-syntax': ['error', ...rawHtmlSinkSelectors, ...schemeAwareColourSelectors, ...typographyColourSelectors, ...percentTextSelectors],
    },
  },
  {
    files: THEME_TOKEN_ONLY_SURFACES,
    rules: {
      'no-restricted-syntax': [
        'error',
        ...rawHtmlSinkSelectors,
        ...schemeAwareColourSelectors,
        ...typographyColourSelectors,
        ...percentTextSelectors,
        ...colourLiteralSelectors,
        ...radiusLiteralSelectors,
      ],
    },
  },
  {
    files: ['src/features/dashboard/widgets/**/*.{ts,tsx}'],
    ignores: ['src/**/*.test.{ts,tsx}', 'src/**/*.spec.{ts,tsx}'],
    rules: {
      '@typescript-eslint/no-restricted-imports': ['error', { patterns: widgetImportRestrictions }],
    },
  },
  sdkLayer('contract', 'host|react|frame|runtime'),
  sdkLayer('host', 'react|frame|runtime'),
  sdkLayer('react', 'frame|runtime'),
  sdkLayer('frame', 'host|react|runtime'),
  {
    files: ['src/features/widget-sdk/runtime/**/*.{ts,tsx}'],
    ignores: ['src/**/*.test.{ts,tsx}', 'src/**/*.spec.{ts,tsx}'],
    rules: {
      '@typescript-eslint/no-restricted-imports': [
        'error',
        {
          patterns: [
            { regex: String.raw`^(?!\./|(\.\./)+(contract/|frame/messages$))`, message: SDK_RUNTIME_MESSAGE },
            { regex: String.raw`^(\.\./)+(contract/|frame/messages$)`, allowTypeImports: true, message: SDK_RUNTIME_MESSAGE },
          ],
        },
      ],
    },
  },
  {
    files: ['**/*.test.{ts,tsx}', '**/*.spec.{ts,tsx}'],
    rules: {
      'no-restricted-syntax': [
        'error',
        ...typographyColourSelectors,
        {
          selector: "CallExpression > Identifier.callee[name=/^(readFileSync|readdirSync|globSync|opendirSync)$/]",
          message: FS_READ_MESSAGE,
        },
        {
          selector:
            "CallExpression > MemberExpression.callee > Identifier.property[name=/^(readFileSync|readdirSync|globSync|opendirSync)$/]",
          message: FS_READ_MESSAGE,
        },
      ],
    },
  },
])
