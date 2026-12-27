// Entry point for the window: node collect.mjs [data folder] [--fresh] [--watch]
import { main } from './view.mjs'

main(process.argv.slice(2))
