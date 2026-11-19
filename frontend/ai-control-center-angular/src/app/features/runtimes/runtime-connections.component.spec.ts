import { TestBed } from '@angular/core/testing';
import { of } from 'rxjs';
import { AuthStore } from '../../core/auth/auth.store';
import { RuntimeApiService } from './runtime-api.service';
import { RuntimeConnectionsComponent } from './runtime-connections.component';
import { AgentRuntimeConnectionDto } from './runtime.models';

describe('RuntimeConnectionsComponent verification boundaries', () => {
  it('shows experimental evidence, safe error and last health without returning the secret', async () => {
    const item: AgentRuntimeConnectionDto = {
      id: 'n8n-1',
      runtimeType: 'N8n',
      displayName: 'Local n8n',
      endpoint: 'http://n8n:5678',
      configurationJson: '{}',
      secretFingerprint: 'sha256:masked',
      status: 'Experimental',
      capabilities: {
        configured: true,
        verifiedContract: false,
        experimental: true,
        supportsStart: true,
        supportsStatus: false,
        supportsCancel: false,
        supportsCallbacks: false,
        supportsIdempotency: false,
        contractVersion: 'v1',
        safeReason: 'Deduplication not guaranteed',
        supportsPolling: false,
        supportsAsyncResult: false,
        verificationSource: 'Pinned runtime evidence',
      },
      lastHealthCheckAt: '2026-11-19T12:00:00Z',
      lastSafeErrorCode: 'runtime_experimental',
      lastSafeError: 'Deduplication not guaranteed',
      createdAt: '',
      updatedAt: '',
      version: 1,
    };
    const api = {
      list: vi.fn(() => of([item])),
      catalog: vi.fn(() => of([])),
      create: vi.fn(() => of(item)),
      validate: vi.fn(() => of(item)),
    };
    await TestBed.configureTestingModule({
      imports: [RuntimeConnectionsComponent],
      providers: [
        { provide: AuthStore, useValue: { hasAnyRole: () => true } },
        { provide: RuntimeApiService, useValue: api },
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(RuntimeConnectionsComponent);
    fixture.detectChanges();
    await vi.waitFor(() => expect(fixture.componentInstance.loading()).toBe(false));
    fixture.detectChanges();
    expect(fixture.nativeElement.textContent).toContain('Experimental');
    expect(fixture.nativeElement.textContent).toContain('runtime_experimental');
    expect(fixture.nativeElement.textContent).toContain(item.lastHealthCheckAt);
    expect(fixture.nativeElement.textContent).not.toContain('Verified: true');

    fixture.componentInstance.form.setValue({
      runtimeType: 'N8n',
      displayName: 'Local n8n',
      endpoint: 'http://n8n:5678',
      secret: 'fictitious-write-only-input',
      configurationJson: '{}',
    });
    await fixture.componentInstance.create();
    fixture.detectChanges();
    expect(fixture.componentInstance.form.controls.secret.value).toBe('');
    expect(fixture.nativeElement.querySelector('input[type="password"]').value).toBe('');
    expect(fixture.nativeElement.textContent).not.toContain('fictitious-write-only-input');
    expect(fixture.componentInstance.items()[0]).not.toHaveProperty('secret');
  });
});
