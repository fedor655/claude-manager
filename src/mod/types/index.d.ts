export type Hold = { text: string; until: number; lang: string }
export type Cold = { text: string; lang: string }

declare module 'claude-code' {
  interface PluginState {
    'limit-pause': { hold: Hold | null; cold: Cold | null }
  }
}
