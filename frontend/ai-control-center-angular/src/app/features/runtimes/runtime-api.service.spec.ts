import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { firstValueFrom } from 'rxjs';
import { RuntimeApiService } from './runtime-api.service';

describe('RuntimeApiService', () => {
  let api: RuntimeApiService;
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
    api = TestBed.inject(RuntimeApiService);
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  it('keeps runtime secrets write-only in create and update request bodies', async () => {
    const create = firstValueFrom(
      api.create('Hermes', 'Hermes', 'http://hermes:8642', 'write-only', '{}'),
    );
    const createRequest = http.expectOne('/api/integrations/v1/agent-runtimes');
    expect(createRequest.request.body.secret).toBe('write-only');
    createRequest.flush({ id: 'runtime-1', secretFingerprint: 'sha256:masked' });
    await create;

    const update = firstValueFrom(
      api.update('runtime/1', 'Hermes', 'http://hermes:8642', null, '{}', 3),
    );
    const updateRequest = http.expectOne('/api/integrations/v1/agent-runtimes/runtime%2F1');
    expect(updateRequest.request.method).toBe('PUT');
    expect(updateRequest.request.body).toEqual({
      displayName: 'Hermes',
      endpoint: 'http://hermes:8642',
      secret: null,
      configurationJson: '{}',
      version: 3,
    });
    updateRequest.flush({ id: 'runtime/1', secretFingerprint: 'sha256:masked' });
    await update;
  });

  it('loads capability catalog and owner-scoped connections separately', async () => {
    const catalog = firstValueFrom(api.catalog());
    http
      .expectOne('/api/integrations/v1/agent-runtimes/catalog')
      .flush([{ runtimeType: 'NativeOpenAI', status: 'Healthy' }]);
    await expect(catalog).resolves.toEqual([{ runtimeType: 'NativeOpenAI', status: 'Healthy' }]);

    const connections = firstValueFrom(api.list());
    http.expectOne('/api/integrations/v1/agent-runtimes').flush([]);
    await expect(connections).resolves.toEqual([]);
  });
});
