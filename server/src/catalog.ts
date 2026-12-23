import toolsJson from './generated/tools.json' with { type: 'json' };
import type { ToolDefinition } from './types.js';

export interface PermissionCategoryDef {
  id: string;
  name: string;
  default_level: number;
  default_enabled: boolean;
}

export interface Catalog {
  protocol_version: string;
  description: string;
  permission_levels: Record<string, string>;
  permission_categories: PermissionCategoryDef[];
  tools: ToolDefinition[];
}

export const catalog = toolsJson as unknown as Catalog;

export const toolByName: Map<string, ToolDefinition> = new Map(catalog.tools.map((t) => [t.name, t]));
