import { Component, computed, inject, OnInit, signal } from '@angular/core';
import { FormBuilder, ReactiveFormsModule, Validators } from '@angular/forms';
import { firstValueFrom } from 'rxjs';
import { AuthStore } from '../../core/auth/auth.store';
import { RuntimeApiService } from './runtime-api.service';
import {
  AgentRuntimeCatalogDto,
  AgentRuntimeConnectionDto,
  AgentRuntimeKind,
  OpenClawGatewayAvailability,
} from './runtime.models';

@Component({
  selector: 'app-runtime-connections',
  imports: [ReactiveFormsModule],
  templateUrl: './runtime-connections.component.html',
  styleUrl: '../stage4.scss',
})
export class RuntimeConnectionsComponent implements OnInit {
  private readonly api = inject(RuntimeApiService);
  private readonly auth = inject(AuthStore);
  private readonly fb = inject(FormBuilder);
  readonly items = signal<AgentRuntimeConnectionDto[]>([]);
  readonly catalog = signal<AgentRuntimeCatalogDto[]>([]);
  readonly loading = signal(true);
  readonly saving = signal(false);
  readonly error = signal('');
  readonly editing = signal<AgentRuntimeConnectionDto | null>(null);
  readonly canManage = computed(() => this.auth.hasAnyRole(['Admin', 'Developer']));
  gatewayLabel(health?: OpenClawGatewayAvailability | null): string {
    return health?.state === 'Available'
      ? 'Gateway доступний'
      : health?.state === 'Unavailable'
        ? 'Gateway недоступний'
        : 'Gateway не перевірено';
  }
  readonly form = this.fb.nonNullable.group({
    runtimeType: ['Hermes' as Exclude<AgentRuntimeKind, 'NativeOpenAI'>, Validators.required],
    displayName: ['', [Validators.required, Validators.minLength(2), Validators.maxLength(100)]],
    endpoint: ['', [Validators.required, Validators.maxLength(2048)]],
    secret: ['', Validators.maxLength(16384)],
    configurationJson: ['{}', Validators.required],
  });

  ngOnInit(): void {
    void this.load();
  }

  async load(): Promise<void> {
    this.loading.set(true);
    this.error.set('');
    try {
      const [items, catalog] = await Promise.all([
        firstValueFrom(this.api.list()),
        firstValueFrom(this.api.catalog()),
      ]);
      this.items.set(items);
      this.catalog.set(catalog);
    } catch {
      this.items.set([]);
      this.catalog.set([]);
      this.error.set('Не вдалося завантажити runtime connections.');
    } finally {
      this.loading.set(false);
    }
  }

  async create(): Promise<void> {
    this.form.markAllAsTouched();
    if (this.form.invalid || this.saving()) return;
    this.saving.set(true);
    this.error.set('');
    try {
      const value = this.form.getRawValue();
      const current = this.editing();
      await firstValueFrom(
        current
          ? this.api.update(
              current.id,
              value.displayName.trim(),
              value.endpoint.trim(),
              value.secret.trim() || null,
              value.configurationJson.trim(),
              current.version,
            )
          : this.api.create(
              value.runtimeType,
              value.displayName.trim(),
              value.endpoint.trim(),
              value.secret.trim() || null,
              value.configurationJson.trim(),
            ),
      );
      this.form.controls.secret.setValue('');
      this.cancelEdit();
      await this.load();
    } catch {
      this.error.set('Runtime connection відхилено. Перевірте allowlisted host і контракт.');
    } finally {
      this.saving.set(false);
    }
  }

  edit(item: AgentRuntimeConnectionDto): void {
    this.editing.set(item);
    this.form.setValue({
      runtimeType: item.runtimeType,
      displayName: item.displayName,
      endpoint: item.endpoint,
      secret: '',
      configurationJson: item.configurationJson,
    });
    this.form.controls.runtimeType.disable();
  }

  cancelEdit(): void {
    this.editing.set(null);
    this.form.reset({
      runtimeType: 'Hermes',
      displayName: '',
      endpoint: '',
      secret: '',
      configurationJson: '{}',
    });
    this.form.controls.runtimeType.enable();
  }

  async validate(item: AgentRuntimeConnectionDto): Promise<void> {
    try {
      await firstValueFrom(this.api.validate(item.id));
      await this.load();
    } catch {
      this.error.set('Health/capability validation не пройшла.');
    }
  }

  async revoke(item: AgentRuntimeConnectionDto): Promise<void> {
    if (!confirm(`Відкликати runtime connection «${item.displayName}»?`)) return;
    await firstValueFrom(this.api.revoke(item.id));
    await this.load();
  }
}
