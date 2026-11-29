import { HttpErrorResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, provideRouter } from '@angular/router';
import { of, throwError } from 'rxjs';
import { DirectionApiService } from '../directions/direction-api.service';
import { ProviderApiService } from '../providers/provider-api.service';
import { ProviderConnectionDto } from '../providers/provider.models';
import { RuntimeApiService } from '../runtimes/runtime-api.service';
import {
  AgentRuntimeCatalogDto,
  AgentRuntimeConnectionDto,
  AgentRuntimeKind,
} from '../runtimes/runtime.models';
import { AgentApiService } from './agent-api.service';
import { AgentFormComponent } from './agent-form.component';

describe('AgentFormComponent AI routing', () => {
  let providerApi: Record<string, ReturnType<typeof vi.fn>>;
  let agentApi: Record<string, ReturnType<typeof vi.fn>>;

  beforeEach(async () => {
    providerApi = {
      list: vi.fn(() =>
        of([connection('github', 'GitHubCopilot'), connection('openai', 'OpenAi')]),
      ),
      models: vi.fn(() =>
        of([
          {
            id: 'model-1',
            displayName: 'Model 1',
            contextWindow: null,
            supportsTools: true,
            supportsStreaming: false,
            inputUsdPerMillionTokens: null,
            outputUsdPerMillionTokens: null,
          },
        ]),
      ),
      capabilities: vi.fn(() =>
        of({
          githubCopilotOAuthEnabled: true,
          githubCopilotPatEnabled: true,
          localCopilotCliEnabled: true,
          localCopilotCliReauthenticationEnabled: false,
          localCopilotCliLogoutEnabled: false,
        }),
      ),
      localCopilotCliStatus: vi.fn(() =>
        of({
          enabled: true,
          availableForCurrentUser: true,
          runtimeState: 'Ready',
          sidecarState: 'Ready',
          authenticationState: 'Active',
        }),
      ),
    };
    agentApi = {
      create: vi.fn(() => of({})),
      update: vi.fn(() => of({})),
      get: vi.fn(),
    };
    await TestBed.configureTestingModule({
      imports: [AgentFormComponent],
      providers: [
        provideRouter([]),
        { provide: AgentApiService, useValue: agentApi },
        {
          provide: DirectionApiService,
          useValue: {
            list: vi.fn(() =>
              of({ items: [], page: 1, pageSize: 100, totalCount: 0, totalPages: 0 }),
            ),
          },
        },
        { provide: ProviderApiService, useValue: providerApi },
        {
          provide: RuntimeApiService,
          useValue: {
            list: vi.fn(() => of([])),
            catalog: vi.fn(() =>
              of([
                runtimeCatalog('NativeOpenAI', 'Healthy', true),
                runtimeCatalog('Hermes', 'NotConfigured', false),
                runtimeCatalog('N8n', 'NotConfigured', false),
                runtimeCatalog('OpenClaw', 'Unsupported', false),
              ]),
            ),
          },
        },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: convertToParamMap({}) } } },
      ],
    }).compileComponents();
  });

  it('builds an ordered paid fallback preset with explicit caps and permissions', async () => {
    const fixture = TestBed.createComponent(AgentFormComponent);
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.componentInstance.providerConnections.set([
      connection('github', 'GitHubCopilot'),
      connection('openai', 'OpenAi'),
    ]);
    fixture.componentInstance.form.controls.maxEstimatedCostUsd.setValue(2);

    fixture.componentInstance.applyPreset('GitHubThenOpenAI');
    const routes = fixture.componentInstance.routes();

    expect(routes.map((route) => route.priority)).toEqual([1, 2]);
    expect(routes[0].paidExecutionAllowed).toBe(false);
    expect(routes[1]).toMatchObject({
      provider: 'OpenAi',
      paidExecutionAllowed: true,
      paidFallbackAllowed: true,
      safetyCapUsd: 2,
      dailyCostCapUsd: 20,
      monthlyCostCapUsd: 200,
    });
  });

  it('reorders and removes routes while keeping contiguous priorities', async () => {
    const fixture = TestBed.createComponent(AgentFormComponent);
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.componentInstance.providerConnections.set([
      connection('github', 'GitHubCopilot'),
      connection('openai', 'OpenAi'),
    ]);
    fixture.componentInstance.applyPreset('GitHubThenOpenAI');

    fixture.componentInstance.moveRoute(1, -1);
    expect(
      fixture.componentInstance.routes().map((route) => [route.provider, route.priority]),
    ).toEqual([
      ['OpenAi', 1],
      ['GitHubCopilot', 2],
    ]);

    fixture.componentInstance.removeRoute(0);
    expect(fixture.componentInstance.routes().map((route) => route.priority)).toEqual([1]);
  });

  it('loads only the selected connection model catalog', async () => {
    const fixture = TestBed.createComponent(AgentFormComponent);
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.componentInstance.providerConnections.set([
      connection('github', 'GitHubCopilot'),
      connection('openai', 'OpenAi'),
    ]);
    fixture.componentInstance.routeForm.controls.connectionId.setValue('github');

    await fixture.componentInstance.connectionChanged();

    expect(providerApi['models']).toHaveBeenCalledWith('github');
    expect(fixture.componentInstance.routeModels().map((model) => model.id)).toEqual(['model-1']);
  });

  it('keeps backend-reported unsupported runtimes unselectable', async () => {
    const fixture = TestBed.createComponent(AgentFormComponent);
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.componentInstance.runtimeCatalog.set([
      runtimeCatalog('OpenClaw', 'Unsupported', false),
    ]);

    expect(
      fixture.componentInstance.runtimeCatalog().find((item) => item.runtimeType === 'OpenClaw')
        ?.status,
    ).toBe('Unsupported');
    expect(fixture.componentInstance.runtimeSelectable('OpenClaw')).toBe(false);
    expect(fixture.componentInstance.runtimeSelectable('NativeOpenAI')).toBe(true);
  });

  it('does not allow experimental n8n selection even when its health was successful', async () => {
    const fixture = TestBed.createComponent(AgentFormComponent);
    fixture.detectChanges();
    await vi.waitFor(() => expect(fixture.componentInstance.loading()).toBe(false));
    const runtime = runtimeCatalog('N8n', 'Experimental', false);
    runtime.capabilities.experimental = true;
    fixture.componentInstance.runtimeCatalog.set([runtime]);
    fixture.componentInstance.form.controls.executionType.setValue('Ai');
    fixture.detectChanges();

    expect(fixture.componentInstance.runtimeSelectable('N8n')).toBe(false);
    const option = fixture.nativeElement.querySelector('option[value="N8n"]');
    expect(option.disabled).toBe(true);
  });

  it('uses server-scoped controlled admission for n8n and stops offering it after revocation', async () => {
    const fixture = TestBed.createComponent(AgentFormComponent);
    fixture.detectChanges();
    await vi.waitFor(() => expect(fixture.componentInstance.loading()).toBe(false));
    const runtime = runtimeCatalog('N8n', 'Healthy', true);
    runtime.capabilities.experimental = true;
    runtime.capabilities.controlledExecutionEnabled = true;
    fixture.componentInstance.runtimeCatalog.set([runtime]);
    expect(fixture.componentInstance.runtimeSelectable('N8n')).toBe(true);
    fixture.componentInstance.runtimeCatalog.set([
      {
        ...runtime,
        capabilities: {
          ...runtime.capabilities,
          verifiedContract: false,
          supportsStart: false,
          controlledExecutionEnabled: false,
        },
      },
    ]);
    expect(fixture.componentInstance.runtimeSelectable('N8n')).toBe(false);
  });

  it('requires server approval for Hermes without changing its experimental/unverified flags', async () => {
    const fixture = TestBed.createComponent(AgentFormComponent);
    fixture.detectChanges();
    await vi.waitFor(() => expect(fixture.componentInstance.loading()).toBe(false));
    const runtime = runtimeCatalog('Hermes', 'Healthy', true);
    runtime.capabilities.verifiedContract = false;
    runtime.capabilities.experimental = true;
    runtime.capabilities.controlledExecutionEnabled = false;
    fixture.componentInstance.runtimeCatalog.set([runtime]);
    expect(fixture.componentInstance.runtimeSelectable('Hermes')).toBe(false);
    runtime.capabilities.controlledExecutionEnabled = true;
    fixture.componentInstance.runtimeCatalog.set([{ ...runtime }]);
    expect(fixture.componentInstance.runtimeSelectable('Hermes')).toBe(true);
    expect(runtime.capabilities.verifiedContract).toBe(false);
    expect(runtime.capabilities.experimental).toBe(true);
    runtime.capabilities.controlledExecutionEnabled = false;
    fixture.componentInstance.runtimeCatalog.set([{ ...runtime }]);
    expect(fixture.componentInstance.runtimeSelectable('Hermes')).toBe(false);
  });

  it('offers an eligible Local Copilot CLI preset and auto-selects the only connection', async () => {
    const fixture = TestBed.createComponent(AgentFormComponent);
    fixture.detectChanges();
    await fixture.whenStable();
    const local = connection('local-cli', 'GitHubCopilotLocalCli');
    local.externalAccountLogin = 'romanpetrukhapp2025-hub';
    local.lastValidatedAt = '2026-11-02T10:00:00Z';
    local.lastSyncedAt = '2026-11-02T10:01:00Z';
    fixture.componentInstance.providerConnections.set([local]);
    fixture.componentInstance.providerCapabilities.set({
      githubCopilotOAuthEnabled: true,
      githubCopilotPatEnabled: true,
      localCopilotCliEnabled: true,
      localCopilotCliReauthenticationEnabled: false,
      localCopilotCliLogoutEnabled: false,
    });
    fixture.componentInstance.localCliStatus.set({
      enabled: true,
      availableForCurrentUser: true,
      runtimeState: 'Ready',
      sidecarState: 'Ready',
      authenticationState: 'Active',
    });

    fixture.componentInstance.applyPreset('LocalCopilotCli' as never);

    const routes = fixture.componentInstance.routes() as unknown as Array<Record<string, unknown>>;
    expect(routes).toHaveLength(1);
    expect(routes[0]).toMatchObject({
      connectionId: 'local-cli',
      provider: 'LocalCopilotCli',
      modelId: 'Auto',
      priority: 1,
      maxAttempts: 1,
      timeoutSeconds: 60,
      paidExecutionAllowed: false,
      paidFallbackAllowed: false,
    });
    expect(fixture.componentInstance.selectedConnection()?.id).toBe('local-cli');
  });

  it('keeps existing routes unchanged when the Local Copilot CLI dependency is unavailable', async () => {
    const fixture = TestBed.createComponent(AgentFormComponent);
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.componentInstance.providerConnections.set([connection('github', 'GitHubCopilot')]);
    const original = fixture.componentInstance.form.controls.modelRoutesJson.value;

    expect(fixture.componentInstance.presetAvailable('LocalCopilotCli')).toBe(false);
    fixture.componentInstance.applyPreset('LocalCopilotCli');

    expect(fixture.componentInstance.form.controls.modelRoutesJson.value).toBe(original);
    expect(fixture.componentInstance.routeError()).toContain('Підключення не знайдено');
  });

  it('saves the single Local CLI route with an explicit owner-scoped connection binding', async () => {
    const fixture = TestBed.createComponent(AgentFormComponent);
    fixture.detectChanges();
    await fixture.whenStable();
    const local = connection('local-cli', 'GitHubCopilotLocalCli');
    local.lastSyncedAt = '2026-11-02T10:01:00Z';
    fixture.componentInstance.providerConnections.set([local]);
    makeLocalEligible(fixture.componentInstance);
    fixture.componentInstance.form.patchValue({
      directionId: '00000000-0000-0000-0000-000000000001',
      name: 'Local AI agent',
      code: 'local-ai-agent',
      executionType: 'Ai',
      systemPrompt: 'bounded system prompt',
    });

    fixture.componentInstance.applyPreset('LocalCopilotCli');
    await fixture.componentInstance.submit();

    expect(agentApi['create']).toHaveBeenCalledOnce();
    const payload = agentApi['create'].mock.calls[0][0] as { modelRoutesJson: string };
    expect(JSON.parse(payload.modelRoutesJson)).toEqual([
      expect.objectContaining({
        provider: 'LocalCopilotCli',
        connectionId: 'local-cli',
        modelId: 'Auto',
        paidExecutionAllowed: false,
        paidFallbackAllowed: false,
      }),
    ]);
  });

  it('shows typed route validation inline with its safe correlation id', async () => {
    agentApi['create'].mockReturnValue(
      throwError(
        () =>
          new HttpErrorResponse({
            status: 400,
            error: {
              code: 'AgentRouteConnectionUnavailable',
              field: 'modelRoutesJson',
              correlationId: 'safe-correlation-id',
            },
          }),
      ),
    );
    const fixture = TestBed.createComponent(AgentFormComponent);
    fixture.detectChanges();
    await fixture.whenStable();
    const local = connection('local-cli', 'GitHubCopilotLocalCli');
    local.lastSyncedAt = '2026-11-02T10:01:00Z';
    fixture.componentInstance.providerConnections.set([local]);
    makeLocalEligible(fixture.componentInstance);
    fixture.componentInstance.form.patchValue({
      directionId: '00000000-0000-0000-0000-000000000001',
      name: 'Local AI agent',
      code: 'local-ai-agent',
      executionType: 'Ai',
      systemPrompt: 'bounded system prompt',
    });
    fixture.componentInstance.applyPreset('LocalCopilotCli');

    await fixture.componentInstance.submit();

    expect(fixture.componentInstance.routeError()).toContain('Вибране підключення недоступне');
    expect(fixture.componentInstance.routeError()).toContain('safe-correlation-id');
  });

  it('persists an owner-scoped delegated runtime without forging provider routes', async () => {
    const fixture = TestBed.createComponent(AgentFormComponent);
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.componentInstance.runtimeConnections.set([runtimeConnection()]);
    fixture.componentInstance.form.patchValue({
      directionId: '00000000-0000-0000-0000-000000000001',
      name: 'Hermes agent',
      code: 'hermes-agent',
      executionType: 'Ai',
      systemPrompt: 'Use the delegated runtime.',
      runtimeType: 'Hermes',
      runtimeConnectionId: '00000000-0000-0000-0000-000000000099',
    });

    await fixture.componentInstance.submit();

    expect(agentApi['create']).toHaveBeenCalledOnce();
    expect(agentApi['create'].mock.calls[0][0]).toEqual(
      expect.objectContaining({
        runtimeType: 'Hermes',
        runtimeConnectionId: '00000000-0000-0000-0000-000000000099',
        modelRoutesJson: '[]',
      }),
    );
  });
});

function runtimeConnection(): AgentRuntimeConnectionDto {
  return {
    id: '00000000-0000-0000-0000-000000000099',
    runtimeType: 'Hermes',
    displayName: 'Hermes fixture',
    endpoint: 'http://hermes:8642',
    configurationJson: '{}',
    secretFingerprint: null,
    status: 'Healthy',
    capabilities: {
      configured: true,
      verifiedContract: true,
      supportsStart: true,
      supportsStatus: true,
      supportsCancel: true,
      supportsCallbacks: false,
      supportsIdempotency: true,
      contractVersion: 'Hermes Runs API v1',
      safeReason: '',
      supportsPolling: true,
      supportsAsyncResult: true,
      verificationSource: 'official fixture',
    },
    lastHealthCheckAt: '2026-11-12T10:00:00Z',
    lastSafeErrorCode: null,
    lastSafeError: null,
    createdAt: '2026-11-12T10:00:00Z',
    updatedAt: '2026-11-12T10:00:00Z',
    version: 1,
  };
}

function runtimeCatalog(
  runtimeType: AgentRuntimeKind,
  status: AgentRuntimeCatalogDto['status'],
  verified: boolean,
): AgentRuntimeCatalogDto {
  return {
    runtimeType,
    displayName: runtimeType === 'NativeOpenAI' ? 'Native Worker' : runtimeType,
    status,
    configuredConnections: verified ? 1 : 0,
    healthyConnections: verified ? 1 : 0,
    capabilities: {
      configured: verified,
      verifiedContract: verified,
      supportsStart: verified,
      supportsStatus: verified,
      supportsCancel: false,
      supportsCallbacks: false,
      supportsIdempotency: true,
      contractVersion: verified ? 'verified' : 'unsupported',
      safeReason: verified ? '' : 'Not verified for execution.',
      supportsPolling: verified,
      supportsAsyncResult: verified,
      verificationSource: 'backend capability catalog',
    },
    lastCheckedAt: null,
    safeReason: verified ? null : 'Not verified for execution.',
  };
}

function makeLocalEligible(component: AgentFormComponent): void {
  component.providerCapabilities.set({
    githubCopilotOAuthEnabled: true,
    githubCopilotPatEnabled: true,
    localCopilotCliEnabled: true,
    localCopilotCliReauthenticationEnabled: false,
    localCopilotCliLogoutEnabled: false,
  });
  component.localCliStatus.set({
    enabled: true,
    availableForCurrentUser: true,
    runtimeState: 'Ready',
    sidecarState: 'Ready',
    authenticationState: 'Active',
  });
}

function connection(
  id: string,
  provider: ProviderConnectionDto['provider'],
): ProviderConnectionDto {
  return {
    id,
    provider,
    displayName: provider,
    status: 'Active',
    credentialFingerprint: null,
    lastValidatedAt: null,
    lastSyncedAt: null,
    revokedAt: null,
    credentialVersion: 1,
    quotaSource: 'Unavailable',
    quotaState: 'Unavailable',
    lastErrorCategory: null,
    lastSafeError: null,
    externalAccountId: null,
    externalAccountLogin: null,
    version: 1,
  };
}
