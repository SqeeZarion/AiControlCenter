export type AgentRuntimeKind = 'NativeOpenAI' | 'Hermes' | 'OpenClaw' | 'N8n';
export type AgentRuntimeConnectionStatus =
  | 'NotConfigured'
  | 'Healthy'
  | 'Degraded'
  | 'Unavailable'
  | 'Unsupported'
  | 'Unknown'
  | 'Revoked'
  | 'Experimental';

export interface AgentRuntimeCapabilities {
  configured: boolean;
  verifiedContract: boolean;
  supportsStart: boolean;
  supportsStatus: boolean;
  supportsCancel: boolean;
  supportsCallbacks: boolean;
  supportsIdempotency: boolean;
  contractVersion: string;
  safeReason: string;
  supportsPolling: boolean;
  supportsAsyncResult: boolean;
  verificationSource: string;
  experimental?: boolean;
  controlledExecutionEnabled?: boolean;
}

export interface AgentRuntimeConnectionDto {
  id: string;
  runtimeType: Exclude<AgentRuntimeKind, 'NativeOpenAI'>;
  displayName: string;
  endpoint: string;
  configurationJson: string;
  secretFingerprint: string | null;
  status: AgentRuntimeConnectionStatus;
  capabilities: AgentRuntimeCapabilities;
  lastHealthCheckAt: string | null;
  lastSafeErrorCode: string | null;
  lastSafeError: string | null;
  createdAt: string;
  updatedAt: string;
  version: number;
  gatewayAvailability?: OpenClawGatewayAvailability | null;
}

export interface OpenClawGatewayAvailability {
  state: 'Available' | 'Unavailable' | 'NotChecked';
  checkedAt: string | null;
  code: string;
}

export interface AgentRuntimeCatalogDto {
  runtimeType: AgentRuntimeKind;
  displayName: string;
  status: AgentRuntimeConnectionStatus;
  configuredConnections: number;
  healthyConnections: number;
  capabilities: AgentRuntimeCapabilities;
  lastCheckedAt: string | null;
  safeReason: string | null;
  gatewayAvailability?: OpenClawGatewayAvailability | null;
}
