import { HttpClient } from '@angular/common/http';
import { Component, inject } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { catchError, of } from 'rxjs';

interface AppVersion {
  version: string;
}

const NOT_REACHABLE = 'notReachable' as const;

@Component({
  selector: 'app-root',
  styleUrl: './app.css',
  templateUrl: './app.html',
})
export class App {
  protected readonly version = toSignal(
    inject(HttpClient)
      .get<AppVersion>('/api/version')
      .pipe(catchError(() => of(NOT_REACHABLE))),
  );
}
